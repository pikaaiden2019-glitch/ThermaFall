using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// Reads TopView .mp4 recordings with the Windows Media Foundation decoder (part of Windows, nothing to install),
// passes every frame through the live detector, and stores only the tracked box per frame as a feature clip.
// No image leaves this process.
static class VideoClips
{
    // ---- Media Foundation interop. Unused vtable slots are placeholders; only their order matters. ----
    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out int value);
        [PreserveSig] int GetUINT64(ref Guid key, out long value);
        void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem();
        void DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, int value);
        void SetUINT64(); void SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount();
        void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaType
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out int value);
        [PreserveSig] int GetUINT64(ref Guid key, out long value);
        void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem();
        void DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, int value);
        void SetUINT64(); void SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount();
        void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64();
        void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem();
        void DeleteAllItems(); void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID(); void SetString();
        void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex();
        void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime(); void GetSampleDuration();
        void SetSampleDuration(); void GetBufferCount(); void GetBufferByIndex();
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int length);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSourceReader
    {
        void GetStreamSelection();
        [PreserveSig] int SetStreamSelection(int streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
        void GetNativeMediaType();
        [PreserveSig] int GetCurrentMediaType(int streamIndex, out IMFMediaType type);
        [PreserveSig] int SetCurrentMediaType(int streamIndex, IntPtr reserved, IMFMediaType type);
        void SetCurrentPosition();
        [PreserveSig] int ReadSample(int streamIndex, int controlFlags, out int actualStreamIndex, out int streamFlags,
            out long timestamp, out IMFSample sample);
    }

    [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IMFMediaType type);
    [DllImport("mfplat.dll")] static extern int MFCreateAttributes(out IMFAttributes attributes, int size);
    [DllImport("mfreadwrite.dll")] static extern int MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string url, IMFAttributes attributes, out IMFSourceReader reader);

    static Guid MajorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static Guid Video = new Guid("73646976-0000-0010-8000-00AA00389B71");
    static Guid Subtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static Guid Rgb32 = new Guid("00000016-0000-0010-8000-00AA00389B71");
    static Guid FrameSize = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    static Guid DefaultStride = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    static Guid EnableVideoProcessing = new Guid("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    const int FirstVideoStream = unchecked((int)0xFFFFFFFC), AllStreams = unchecked((int)0xFFFFFFFE);
    const int EndOfStream = 2;
    static bool started;

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new IOException(String.Format("{0} failed (0x{1:X8})", what, hr));
    }

    // Calls back with each decoded frame (32-bit RGB, top-down) and its time in seconds. The bitmap is disposed after the call.
    public static void Decode(string path, Action<double, Bitmap> frame)
    {
        if (!started) { Check(MFStartup(0x00020070, 0), "MFStartup"); started = true; }
        IMFAttributes attributes = null;
        IMFSourceReader reader = null;
        IMFMediaType wanted = null, actual = null;
        try
        {
            Check(MFCreateAttributes(out attributes, 1), "MFCreateAttributes");
            Check(attributes.SetUINT32(ref EnableVideoProcessing, 1), "video processing");
            Check(MFCreateSourceReaderFromURL(Path.GetFullPath(path), attributes, out reader), "open " + Path.GetFileName(path));
            Check(reader.SetStreamSelection(AllStreams, false), "deselect streams");
            Check(reader.SetStreamSelection(FirstVideoStream, true), "select video");
            Check(MFCreateMediaType(out wanted), "MFCreateMediaType");
            Check(wanted.SetGUID(ref MajorType, ref Video), "major type");
            Check(wanted.SetGUID(ref Subtype, ref Rgb32), "RGB32");
            Check(reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, wanted), "RGB32 output");
            Check(reader.GetCurrentMediaType(FirstVideoStream, out actual), "output type");
            long size;
            Check(actual.GetUINT64(ref FrameSize, out size), "frame size");
            int width = (int)(size >> 32), height = (int)(size & 0xffffffff), stride;
            if (actual.GetUINT32(ref DefaultStride, out stride) < 0) stride = width * 4;
            byte[] pixels = new byte[Math.Abs(stride) * height];
            while (true)
            {
                int index, flags;
                long time;
                IMFSample sample;
                Check(reader.ReadSample(FirstVideoStream, 0, out index, out flags, out time, out sample), "ReadSample");
                if (sample == null) { if ((flags & EndOfStream) != 0) break; continue; }
                IMFMediaBuffer buffer = null;
                try
                {
                    Check(sample.ConvertToContiguousBuffer(out buffer), "buffer");
                    IntPtr data; int max, length;
                    Check(buffer.Lock(out data, out max, out length), "lock");
                    try { Marshal.Copy(data, pixels, 0, Math.Min(length, pixels.Length)); }
                    finally { buffer.Unlock(); }
                }
                finally
                {
                    if (buffer != null) Marshal.ReleaseComObject(buffer);
                    Marshal.ReleaseComObject(sample);
                }
                using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb))
                {
                    var bits = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    try
                    {
                        int row = Math.Abs(stride);
                        for (int y = 0; y < height; y++)
                        {
                            // A negative stride means the decoder delivers rows bottom-up.
                            int source = (stride < 0 ? height - 1 - y : y) * row;
                            Marshal.Copy(pixels, source, bits.Scan0 + y * bits.Stride, width * 4);
                        }
                    }
                    finally { bitmap.UnlockBits(bits); }
                    frame(time / 1e7, bitmap);
                }
                if ((flags & EndOfStream) != 0) break;
            }
        }
        finally
        {
            if (actual != null) Marshal.ReleaseComObject(actual);
            if (wanted != null) Marshal.ReleaseComObject(wanted);
            if (reader != null) Marshal.ReleaseComObject(reader);
            if (attributes != null) Marshal.ReleaseComObject(attributes);
        }
    }

    // Label from the TopView file name, e.g. 20261220142920-1_Vid-FallTo.mp4. -1 when the name is not recognized.
    public static int LabelOf(string file, out string tag)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        int cut = name.IndexOf("_Vid-", StringComparison.OrdinalIgnoreCase);
        tag = cut >= 0 ? name.Substring(cut + 5) : name;
        tag = System.Text.RegularExpressions.Regex.Replace(tag, @"\s*\(\d+\)$", "");
        string t = tag.ToLowerInvariant();
        if (t.StartsWith("fall")) return 2;
        if (t.StartsWith("lay") || t.StartsWith("lie") || t.StartsWith("rest") || t.StartsWith("nap")) return 1;
        if (t.StartsWith("normal") || t.StartsWith("sit") || t.StartsWith("stand") || t.StartsWith("walk") ||
            t.StartsWith("bend") || t.StartsWith("crouch") || t.StartsWith("kneel") || t.StartsWith("exercise") ||
            t.StartsWith("stretch") || t.StartsWith("pick")) return 0;
        return -1;
    }

    // Floor line for the recording camera. It sits at about waist height, so a standing person's middle
    // stays near the horizon (46–55% of the image height in the everyday clips, at any distance).
    // The line goes just below that. It was set from the everyday clips only, not from the falls.
    public const double Floor = .56;
    // TopView rescales its palette for the first seconds of a recording; those frames are skipped.
    const double WashedOut = .35;

    // Share of sampled pixels the detector would call warm. A normal room is mostly cool blue.
    static double WarmShare(Bitmap b)
    {
        var bits = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte[] row = new byte[b.Width * 4];
            int warm = 0, total = 0;
            for (int y = 0; y < b.Height; y += 4)
            {
                Marshal.Copy(bits.Scan0 + y * bits.Stride, row, 0, row.Length);
                for (int x = 0; x < b.Width; x += 4, total++)
                {
                    int blue = row[x * 4], green = row[x * 4 + 1], red = row[x * 4 + 2];
                    if (Math.Max(red, green) - blue > 20 || (green >= 120 && green - blue > -25)) warm++;
                }
            }
            return (double)warm / Math.Max(1, total);
        }
        finally { b.UnlockBits(bits); }
    }

    // Every third recording of each kind, in time order, is held out from training.
    public static bool IsHeldOut(string clipName) { return clipName.EndsWith("_test", StringComparison.OrdinalIgnoreCase); }

    public sealed class Imported
    {
        public string File, Tag;
        public bool HeldOut;
        public double Trimmed;
        public int Label, Frames, Tracked;
        public double Seconds, Fps;
        public List<double> Times = new List<double>();
        public List<Blob> Blobs = new List<Blob>();
        public int Width, Height;
    }

    // --videos [folder] [dump]: converts every labeled .mp4 to a feature clip and scores the current models on it.
    public static int Run(string[] args)
    {
        string folder = args.Length > 1 ? args[1] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "thermalFallData");
        string dump = args.Length > 2 ? args[2] : null;
        var clips = new List<Imported>();
        var perTag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.GetFiles(folder, "*.mp4").OrderBy(f => Path.GetFileName(f)))
        {
            string tag;
            int label = LabelOf(file, out tag);
            if (label < 0) { Console.WriteLine("Skipped {0}: label not recognized from the name.", Path.GetFileName(file)); continue; }
            int seen;
            perTag.TryGetValue(tag, out seen);
            perTag[tag] = seen + 1;
            var clip = new Imported { File = file, Tag = tag, Label = label, HeldOut = seen % 3 == 2, Trimmed = double.NaN };
            try
            {
                int n = 0;
                Decode(file, (t, bitmap) =>
                {
                    if (double.IsNaN(clip.Trimmed))
                    {
                        if (WarmShare(bitmap) > WashedOut) { n++; return; }
                        clip.Trimmed = t;
                    }
                    Blob blob = Detector.Detect(bitmap);
                    clip.Times.Add(t);
                    clip.Blobs.Add(blob);
                    clip.Width = bitmap.Width;
                    clip.Height = bitmap.Height;
                    if (blob.Found || !blob.Box.IsEmpty) clip.Tracked++;
                    if (dump != null && n % 25 == 0)
                    {
                        Directory.CreateDirectory(dump);
                        using (var g = Graphics.FromImage(bitmap))
                        using (var pen = new Pen(Color.White, 2))
                        {
                            RectangleF b = blob.Box;
                            if (!b.IsEmpty) g.DrawRectangle(pen, b.X * bitmap.Width, b.Y * bitmap.Height, b.Width * bitmap.Width, b.Height * bitmap.Height);
                            g.DrawLine(Pens.Black, 0, (float)Floor * bitmap.Height, bitmap.Width, (float)Floor * bitmap.Height);
                        }
                        bitmap.Save(Path.Combine(dump, Path.GetFileNameWithoutExtension(file) + "_" + n.ToString("000") + ".png"), ImageFormat.Png);
                    }
                    n++;
                });
                clip.Frames = clip.Times.Count;
                clip.Seconds = clip.Frames > 1 ? clip.Times[clip.Frames - 1] - clip.Times[0] : 0;
                clip.Fps = clip.Seconds > 0 ? (clip.Frames - 1) / clip.Seconds : 0;
                clips.Add(clip);
                // The train/test split depends on every recording in the folder, so only a full import saves clips.
                if (dump == null) Save(clip);
            }
            catch (Exception ex) { Console.WriteLine("Skipped {0}: {1}", Path.GetFileName(file), ex.Message); }
        }
        Console.WriteLine("Imported {0} videos into {1} (numbers only).", clips.Count, Recordings.Root);
        string report = Score(clips);
        Console.WriteLine(report);
        // A frame dump is for debugging a few clips; only a full import rewrites the report.
        if (dump == null) File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Monitor", "real-videos.md"), report);
        return 0;
    }

    static void Save(Imported clip)
    {
        var c = new Recordings.Clip(clip.Label, Floor);
        double aspect = (double)clip.Width / Math.Max(1, clip.Height);
        for (int i = 0; i < clip.Frames; i++) c.Add(clip.Times[i], clip.Blobs[i], aspect);
        string name = "video_" + Path.GetFileNameWithoutExtension(clip.File);
        // Remove the other split's copy so a clip is never both in training and held out.
        string stale = Path.Combine(Path.GetDirectoryName(c.Save(name + (clip.HeldOut ? "_test" : ""))), name + (clip.HeldOut ? "" : "_test") + ".csv");
        if (File.Exists(stale)) File.Delete(stale);
    }

    static readonly string[] LabelNames = { "Everyday", "Intentional lie-down", "Staged fall" };

    // Replays each clip through the v11 rules and each sequence model, exactly as the monitor would see it.
    static string Score(List<Imported> clips)
    {
        var names = new List<string> { "v11 rules" };
        var models = new List<SequenceModel> { null };
        // fall-lstm.txt is the model the monitor uses (simulation plus real videos and live lie-downs). fall-lstm-sim.txt
        // is the simulation-only model used before v25, kept for comparison.
        string simOnly = Path.Combine(Path.GetDirectoryName(Training.LstmPath), "fall-lstm-sim.txt");
        foreach (var candidate in new[] { new[] { "LSTM trained on simulation only (before v25)", simOnly }, new[] { "LSTM in use (with real and live clips)", Training.LstmPath } })
        {
            if (!File.Exists(candidate[1])) continue;
            try { models.Add(SequenceModel.Load(candidate[1])); names.Add(candidate[0]); } catch { }
        }
        var s = new StringBuilder();
        s.AppendLine("# Real recorded videos");
        s.AppendLine();
        s.AppendLine("Generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " by `ThermoCareSentinel --videos`. Each TopView recording (25 fps, about 7 s) is decoded with the Windows video decoder, passed through the live detector frame by frame, and replayed through each detector. Only box numbers are kept; no image is saved.");
        s.AppendLine();
        s.AppendLine(String.Format(CultureInfo.InvariantCulture, "- Floor line {0:F2} of the image height, set from the everyday clips (a standing person's middle stays at 46–55%).", Floor));
        s.AppendLine("- Frames at the start of a recording, while TopView is still adjusting its colors, are skipped.");
        s.AppendLine("- Every third recording of each kind (in time order) is **held out**: never used for training or for choosing thresholds.");
        s.AppendLine("- Verdict = the monitor's conclusion about the low episode by the end of the clip: **fall-like** (alerts after 4 s down), **intentional** (waits 10 min), **unclear** (v11 20 s stillness rule), or **never low** (not on the floor by the floor rule).");
        s.AppendLine();
        var verdicts = new Dictionary<Imported, string[]>();
        var alarms = new Dictionary<Imported, double[]>();
        foreach (Imported c in clips)
        {
            var v = new string[models.Count];
            var at = new double[models.Count];
            for (int m = 0; m < models.Count; m++) v[m] = Replay(c, models[m], out at[m]);
            verdicts[c] = v;
            alarms[c] = at;
        }
        foreach (bool heldOut in new[] { true, false })
        {
            var part = clips.Where(c => c.HeldOut == heldOut).ToList();
            if (part.Count == 0) continue;
            s.AppendLine(heldOut ? "## Held-out recordings (the honest test)" : "## Training recordings (the retrained model has seen these)");
            s.AppendLine();
            s.AppendLine("| Label | Clips | " + String.Join(" | ", names.Select(n => n + ": fall-like")) + " | " +
                String.Join(" | ", names.Skip(1).Select(n => n + ": intentional")) + " |");
            s.AppendLine("|---|---:|" + String.Concat(Enumerable.Repeat("---:|", names.Count * 2 - 1)));
            for (int label = 0; label < 3; label++)
            {
                var group = part.Where(c => c.Label == label).ToList();
                if (group.Count == 0) continue;
                var cells = new List<string>();
                for (int m = 0; m < models.Count; m++) cells.Add(group.Count(c => verdicts[c][m] == "fall-like").ToString());
                for (int m = 1; m < models.Count; m++) cells.Add(group.Count(c => verdicts[c][m] == "intentional").ToString());
                s.AppendLine(String.Format("| {0} | {1} | {2} |", LabelNames[label], group.Count, String.Join(" | ", cells)));
            }
            s.AppendLine();
            s.AppendLine("Check-in sounded before the clip ended:");
            s.AppendLine();
            s.AppendLine("| Label | Clips | " + String.Join(" | ", names) + " |");
            s.AppendLine("|---|---:|" + String.Concat(Enumerable.Repeat("---:|", names.Count)));
            for (int label = 0; label < 3; label++)
            {
                var group = part.Where(c => c.Label == label).ToList();
                if (group.Count == 0) continue;
                var cells = new List<string>();
                for (int m = 0; m < models.Count; m++) cells.Add(group.Count(c => !double.IsNaN(alarms[c][m])).ToString());
                s.AppendLine(String.Format("| {0} | {1} | {2} |", LabelNames[label], group.Count, String.Join(" | ", cells)));
            }
            s.AppendLine();
            s.AppendLine("Good: staged falls fall-like; lie-downs intentional (or at least not fall-like); everyday never fall-like.");
            s.AppendLine();
        }
        s.AppendLine("## Every recording");
        s.AppendLine();
        s.AppendLine("| Video | Kind | Split | Skipped (s) | Tracked | " + String.Join(" | ", names) + " |");
        s.AppendLine("|---|---|---|---:|---:|" + String.Concat(Enumerable.Repeat("---|", names.Count)));
        foreach (Imported c in clips)
            s.AppendLine(String.Format(CultureInfo.InvariantCulture, "| {0} | {1} | {2} | {3:F1} | {4:P0} | {5} |",
                Path.GetFileNameWithoutExtension(c.File).Split('_')[0], c.Tag, c.HeldOut ? "held out" : "train",
                double.IsNaN(c.Trimmed) ? 0 : c.Trimmed, (double)c.Tracked / Math.Max(1, c.Frames), String.Join(" | ", Enumerable.Range(0, models.Count).Select(m => verdicts[c][m] +
                    (double.IsNaN(alarms[c][m]) ? "" : ", **check-in at " + alarms[c][m].ToString("F1", CultureInfo.InvariantCulture) + " s**")))));
        return s.ToString();
    }

    static string Replay(Imported c, SequenceModel model, out double alarm)
    {
        alarm = double.NaN;
        var d = model == null ? new Detector(Training.Fast, Training.Slow, Floor) : new Detector(Training.Fast, Training.Slow, Floor, model, Training.Rest);
        int verdict = Detector.NotLow;
        double t0 = c.Times.Count > 0 ? c.Times[0] : 0;
        for (int i = 0; i < c.Frames; i++)
        {
            Result r = d.Observe(c.Times[i] - t0, c.Blobs[i], c.Width, c.Height, true);
            if (r.Low) verdict = r.Verdict;
            if (r.Alert && double.IsNaN(alarm)) alarm = c.Times[i] - t0;
        }
        switch (verdict)
        {
            case Detector.FallLike: return "fall-like";
            case Detector.Intentional: return "intentional";
            case Detector.Unclear: return "unclear";
            default: return "never low";
        }
    }
}