using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Floor % is measured down from the top, so the up arrow (and wheel) should move the line up: lower the value.
sealed class FloorUpDown : NumericUpDown
{
    public override void UpButton() { base.DownButton(); }
    public override void DownButton() { base.UpButton(); }
}

sealed class MonitorWindow : Form
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    const double Fast = 4, Slow = 20, Rest = 600, ClipSeconds = 20;
    static readonly Color Page = Color.FromArgb(13,22,32), Card = Color.FromArgb(23,36,49),
        Muted = Color.FromArgb(175,193,210), Mint = Color.FromArgb(100,236,195),
        Amber = Color.FromArgb(255,198,102), Coral = Color.FromArgb(255,124,107),
        Calm = Color.FromArgb(190,232,140);
    readonly Label source, state, advice, tracking, low, still, rate, floorLabel, notice, modelLine, scenarioTitle, scenarioHint;
    readonly Button connect, stop, demo, acknowledge, record;
    readonly CheckBox reveal, overlayCheck;
    // Live mode: the last 40 s of tracked-box numbers, saved when a check-in fires so it can be replayed. No images.
    readonly Queue<KeyValuePair<double,string>> history = new Queue<KeyValuePair<double,string>>();
    bool alertSaved;
    string lastAlertFile;
    // Sends the email if a live check-in is still unanswered when this fires.
    readonly Timer emailWait = new Timer { Interval = EmailAlert.WaitSeconds*1000 };
    Label footer;
    bool emailOn;
    string emailReason;
    Overlay overlay;
    // Room temperature, read from TopView's scale every 15 s while monitoring live.
    RoomTemperature room;
    double roomNext, roomCelsius=double.NaN;
    int coldReadings;
    bool coldWarned;
    Button pause;
    // paused: the user pressed Pause. hiddenSince: when TopView went out of sight (NaN while visible).
    bool paused;
    double hiddenSince=double.NaN;
    readonly NumericUpDown floor;
    readonly ComboBox scenario, recordLabel;
    // Null when no trained sequence model is available: the detector then runs the v11 rules only.
    readonly SequenceModel model;
    readonly string modelNotice = "";
    Recordings.Clip clip;
    int clipLabel;
    double demoFloor = double.NaN;
    readonly PictureBox preview;
    readonly Timer timer = new Timer { Interval = 80 };
    readonly Timer reminder = new Timer { Interval = 3000 };
    readonly Stopwatch watch = new Stopwatch();
    TopViewFeed feed;
    Bitmap frame;
    Detector detector;
    Result result = new Result();
    double lastRate;
    int samples, demoIndex;
    bool simulation;
    // Playback of a recorded TopView .mp4 through the same detector. Frames are kept at half size in memory only.
    bool playing;
    string playName;
    readonly List<Bitmap> playFrames = new List<Bitmap>();
    readonly List<double> playTimes = new List<double>();
    readonly List<Blob> playBlobs = new List<Blob>();
    int playWidth, playHeight, playNext;
    const string PlayItem = "Play a recording…";
    readonly Dictionary<Control,Rectangle> layout = new Dictionary<Control,Rectangle>();
    Rectangle home;

    Label TextAt(string text, int x, int y, int width, int height, int size, Color color, bool bold=false)
    {
        var label = new Label {
            Text=text, ForeColor=color, Font=new Font("Segoe UI",size,bold ? FontStyle.Bold : FontStyle.Regular,GraphicsUnit.Pixel),
            TextAlign=ContentAlignment.MiddleLeft, Bounds=new Rectangle(x,y,width,height)
        };
        Controls.Add(label);
        return label;
    }

    Button ActionButton(string title, int x, int y, int width, Color back, Action action)
    {
        var b = new Button {
            Text=title, Bounds=new Rectangle(x,y,width,42), FlatStyle=FlatStyle.Flat,
            BackColor=back, ForeColor=back==Card ? Color.White : Page,
            Font=new Font("Segoe UI",15,FontStyle.Bold,GraphicsUnit.Pixel), Cursor=Cursors.Hand
        };
        b.FlatAppearance.BorderSize=0;
        b.Click += delegate { action(); };
        Controls.Add(b);
        return b;
    }

    Label Metric(string name, int y)
    {
        TextAt(name,482,y,175,30,15,Muted);
        var value = TextAt("—",655,y,208,30,16,Color.White,true);
        value.TextAlign=ContentAlignment.MiddleRight;
        return value;
    }

    MonitorWindow()
    {
        try
        {
            if(File.Exists(Training.LstmPath))
            {
                model=SequenceModel.Load(Training.LstmPath);
                // Constructing a detector validates that the model matches the feature set.
                new Detector(Fast,Slow,.65,model,Rest);
            }
            else modelNotice="No trained model found — using v11 rules only. Run --train.";
        }
        catch(Exception ex)
        {
            model=null;
            modelNotice="Trained model could not be loaded ("+ex.Message+") — using v11 rules only. Run --train.";
        }
        Text="ThermoCare Sentinel "+Version+"  |  Local fall monitor";
        Font=new Font("Segoe UI",15,GraphicsUnit.Pixel);
        AutoScaleMode=AutoScaleMode.None;
        ClientSize=new Size(896,654);
        FormBorderStyle=FormBorderStyle.FixedSingle;
        MaximizeBox=false;
        StartPosition=FormStartPosition.CenterScreen;
        BackColor=Page;
        ForeColor=Color.White;
        DoubleBuffered=true;
        KeyPreview=true;
        TextAt("ThermoCare",26,15,193,46,29,Color.White,true);
        TextAt("Sentinel",219,15,130,46,29,Mint,true);
        TextAt(Version,352,28,100,28,17,Muted,true);
        connect=ActionButton("Select TopView image",462,20,200,Mint,SelectFeed);
        pause=ActionButton("Pause",670,20,96,Card,TogglePause);
        stop=ActionButton("Stop  ·  Esc",774,20,94,Card,Stop);
        source=TextAt("DEMO PREVIEW",29,78,240,32,14,Mint,true);
        rate=TextAt("",264,78,178,32,14,Muted);
        rate.TextAlign=ContentAlignment.MiddleRight;
        preview=new PictureBox { Bounds=new Rectangle(29,117,413,395),BackColor=Color.FromArgb(5,13,22) };
        preview.Paint += DrawPreview;
        Controls.Add(preview);
        reveal=new CheckBox { Text="Show live thermal image",Bounds=new Rectangle(29,525,238,34),Checked=false };
        Controls.Add(reveal);
        reveal.CheckedChanged+=delegate { preview.Invalidate(); };
        floorLabel=TextAt("Floor %",279,525,81,34,15,Muted);
        floor=new FloorUpDown { Minimum=35, Maximum=90, Value=56, Increment=1, Bounds=new Rectangle(361,530,81,31) };
        Controls.Add(floor);
        floor.ValueChanged += delegate {
            if(timer.Enabled && !simulation && !result.Alert && clip==null)
            {
                detector=NewDetector(FloorFraction);
                notice.Text="Floor updated. Posture timing restarted.";
            }
            preview.Invalidate();
        };
        TextAt("CHECK-IN STATUS",482,78,381,32,14,Muted,true);
        state=TextAt("Ready",480,110,389,52,30,Color.White,true);
        advice=TextAt("",482,168,385,88,17,Muted);
        tracking=Metric("Thermal target",260);
        low=Metric("Low posture",292);
        still=Metric("Still on floor",324);
        modelLine=Metric("Sequence model",356);
        modelLine.Font=new Font("Segoe UI",13,FontStyle.Bold,GraphicsUnit.Pixel);
        acknowledge=ActionButton("I'm OK  ·  Silence alert",482,392,381,Coral,Acknowledge);
        scenarioTitle=TextAt("SIMULATED SCENARIO",482,449,382,29,14,Muted,true);
        scenario=new ComboBox { Bounds=new Rectangle(482,489,235,36),DropDownStyle=ComboBoxStyle.DropDownList,
            Font=new Font("Segoe UI",17,GraphicsUnit.Pixel),DropDownHeight=270 };
        scenario.Items.AddRange(Scenarios.Names);
        scenario.Items.Add(PlayItem);
        scenario.SelectedIndex=0;
        Controls.Add(scenario);
        demo=ActionButton("Run demo",727,483,136,Card,RunDemo);
        // Live mode only: records labelled clips of tracked-box numbers for retraining. No image is saved.
        recordLabel=new ComboBox { Bounds=new Rectangle(482,489,235,36),DropDownStyle=ComboBoxStyle.DropDownList,
            Font=new Font("Segoe UI",15,GraphicsUnit.Pixel) };
        recordLabel.Items.AddRange(Recordings.Labels);
        recordLabel.SelectedIndex=0;
        Controls.Add(recordLabel);
        record=ActionButton("Record 20 s clip",727,483,136,Card,StartClip);
        record.Font=new Font("Segoe UI",14,FontStyle.Bold,GraphicsUnit.Pixel);
        scenarioHint=TextAt("Simulations run locally and use generated shapes.",482,530,392,30,14,Muted);
        notice=TextAt("",29,568,837,46,15,Amber);
        // Live mode: draw the box, floor line and status on top of the TopView image itself.
        overlayCheck=new CheckBox { Text="Show box and status on the TopView image",Bounds=new Rectangle(29,560,420,28),Checked=true,Visible=false };
        Controls.Add(overlayCheck);
        overlayCheck.CheckedChanged+=delegate { SyncOverlay(); };
        footer=TextAt("",29,615,660,28,14,Muted);
        ActionButton("Email alerts…",706,609,160,Card,ShowEmailSettings).Height=36;
        RefreshEmail();
        timer.Tick+=delegate { TickFrame(); };
        emailWait.Tick+=delegate { emailWait.Stop(); SendEmail(); };
        reminder.Tick+=delegate { System.Media.SystemSounds.Exclamation.Play(); };
        KeyDown+=delegate(object sender,KeyEventArgs e) {
            if(e.KeyCode==Keys.Escape && timer.Enabled) { Stop(); e.SuppressKeyPress=true; }
        };
        FormClosed+=delegate { timer.Dispose(); reminder.Dispose(); emailWait.Dispose(); ClearFrame(); ClearPlayback(); CloseOverlay(); };
        foreach(Control control in Controls) layout.Add(control,control.Bounds);
        Stop();
    }

    // The build number comes from the file name Build.cmd gives the program, e.g. ThermoCareSentinel-v23.exe.
    static string Version
    {
        get
        {
            var m=System.Text.RegularExpressions.Regex.Match(Path.GetFileNameWithoutExtension(Application.ExecutablePath),@"-v(\d+)$");
            return m.Success ? "v"+m.Groups[1].Value : "dev";
        }
    }
    double FloorFraction { get { return (double)floor.Value/100; } }
    // A generated demo uses its episode's own floor line; everything else uses the Floor % control.
    double ActiveFloor { get { return simulation && !double.IsNaN(demoFloor) ? demoFloor : FloorFraction; } }

    void Remember(double t, Blob blob, double aspect)
    {
        history.Enqueue(new KeyValuePair<double,string>(t,String.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0:F3},{1},{2:F4},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4}",t,blob.Found ? 1 : 0,blob.Box.Left,blob.Box.Top,blob.Box.Right,blob.Box.Bottom,blob.Fill,aspect)));
        while(history.Count>0 && t-history.Peek().Key>40) history.Dequeue();
    }
    // Same layout as a feature clip, so the training tools can replay it.
    void SaveAlert()
    {
        alertSaved=true;
        try
        {
            string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ThermoCare","Alerts");
            Directory.CreateDirectory(dir);
            string path=Path.Combine(dir,DateTime.Now.ToString("yyyyMMdd_HHmmss")+".csv");
            var text=new System.Text.StringBuilder();
            text.AppendLine("# thermocare-alert-clip 1");
            text.AppendLine("# reason "+result.Reason);
            text.AppendLine("# floor "+ActiveFloor.ToString("R",System.Globalization.CultureInfo.InvariantCulture));
            text.AppendLine("t,found,left,top,right,bottom,fill,frame_aspect");
            foreach(var row in history) text.AppendLine(row.Value);
            File.WriteAllText(path,text.ToString());
            lastAlertFile=path;
        }
        catch(Exception) { lastAlertFile=null; }
    }
    void CloseOverlay()
    {
        if(overlay==null) return;
        overlay.Close();
        overlay.Dispose();
        overlay=null;
    }
    // The overlay exists only while monitoring TopView live with the option checked.
    void SyncOverlay()
    {
        bool want=overlayCheck.Checked && timer.Enabled && !simulation && feed!=null;
        if(!want) { CloseOverlay(); return; }
        if(overlay!=null) return;
        overlay=new Overlay(feed.Area);
        overlay.Show();
        if(!overlay.CaptureExcluded)
        {
            // Without capture exclusion the monitor would read the overlay as part of the image.
            CloseOverlay();
            overlayCheck.Checked=false;
            notice.Text="This version of Windows cannot hide the overlay from screen capture, so it is off.";
        }
    }
    Detector NewDetector(double floorFraction)
    {
        return model==null ? new Detector(Fast,Slow,floorFraction) : new Detector(Fast,Slow,floorFraction,model,Rest);
    }

    void DrawPreview(object sender, PaintEventArgs e)
    {
        Graphics g=e.Graphics;
        Rectangle box=preview.ClientRectangle;
        if(frame!=null)
        {
            double scale=Math.Min((double)box.Width/frame.Width,(double)box.Height/frame.Height);
            int w=(int)(frame.Width*scale), h=(int)(frame.Height*scale);
            box=new Rectangle((box.Width-w)/2,(box.Height-h)/2,w,h);
            if(simulation || reveal.Checked) g.DrawImage(frame,box);
            else
            {
                using(var brush=new SolidBrush(Card)) g.FillRectangle(brush,box);
                using(var grid=new Pen(Color.FromArgb(32,Color.White)))
                for(int i=1;i<8;i++)
                {
                    int x=box.Left+box.Width*i/8, y=box.Top+box.Height*i/8;
                    g.DrawLine(grid,x,box.Top,x,box.Bottom);
                    g.DrawLine(grid,box.Left,y,box.Right,y);
                }
            }
        }
        if(result.Found)
        {
            RectangleF b=result.Box;
            using(var pen=new Pen(result.Low ? Amber : Mint,3){LineJoin=LineJoin.Round})
            {
                if(result.Outline!=null && result.Outline.Length>=3)
                {
                    var shape=new PointF[result.Outline.Length];
                    for(int i=0;i<shape.Length;i++) shape[i]=new PointF(box.Left+result.Outline[i].X*box.Width,box.Top+result.Outline[i].Y*box.Height);
                    g.DrawPolygon(pen,shape);
                }
                else g.DrawRectangle(pen,box.Left+b.X*box.Width,box.Top+b.Y*box.Height,b.Width*box.Width,b.Height*box.Height);
            }
        }
        using(var line=new Pen(Amber,2))
        {
            line.DashStyle=DashStyle.Dash;
            int y=box.Top+(int)(box.Height*ActiveFloor);
            g.DrawLine(line,box.Left,y,box.Right,y);
        }
    }
    void ClearFrame()
    {
        if(frame!=null) frame.Dispose();
        frame=null;
    }
    void ControlsForRun(bool running)
    {
        bool locked=running || result.Alert;
        demo.Enabled=scenario.Enabled=connect.Enabled=!locked;
        floor.Enabled=!result.Alert && (!running || !simulation) && clip==null;
        bool live=running && !simulation;
        scenario.Visible=demo.Visible=!live;
        recordLabel.Visible=record.Visible=live;
        recordLabel.Enabled=record.Enabled=live && clip==null;
        scenarioTitle.Text=live ? "RECORD TRAINING CLIP" : "SIMULATED SCENARIO";
        scenarioHint.Text=live ? "Saves tracked-box numbers only. No image is stored." :
            "Simulations run locally and use generated shapes.";
        stop.Enabled=running;
        pause.Enabled=running && !result.Alert;
        pause.Visible=!result.Alert || home.IsEmpty;
        reveal.Enabled=running && !simulation;
        acknowledge.Enabled=result.Alert;
        acknowledge.Visible=result.Alert;
        floorLabel.ForeColor=floor.Enabled ? Mint : Muted;
    }
    // A centered portrait preview often leaves only half a laptop screen free.
    void DockBeside(Rectangle area)
    {
        home=Bounds;
        SuspendLayout();
        foreach(Control control in Controls) control.Visible=false;
        ClientSize=new Size(412,690);
        source.SetBounds(16,10,175,30);
        rate.SetBounds(194,10,200,30);
        preview.SetBounds(16,47,380,231);
        reveal.SetBounds(16,283,222,35);
        floorLabel.SetBounds(245,283,77,35);
        floor.SetBounds(320,287,76,30);
        state.SetBounds(14,320,384,44);
        advice.SetBounds(15,366,382,80);
        low.SetBounds(15,450,180,30);
        still.SetBounds(198,450,197,30);
        low.TextAlign=ContentAlignment.MiddleLeft;
        modelLine.SetBounds(15,482,381,30);
        modelLine.TextAlign=ContentAlignment.MiddleLeft;
        notice.SetBounds(15,516,383,60);
        recordLabel.SetBounds(16,586,222,30);
        record.SetBounds(244,582,152,38);
        stop.SetBounds(16,630,114,48);
        acknowledge.SetBounds(138,630,258,48);
        pause.SetBounds(138,630,258,48);
        overlayCheck.SetBounds(16,514,380,26);
        notice.SetBounds(15,542,383,42);
        foreach(Control c in new Control[]{source,rate,preview,reveal,floorLabel,floor,state,advice,low,still,modelLine,notice,overlayCheck,recordLabel,record,stop,pause})
            c.Visible=true;
        var work=Screen.FromRectangle(area).WorkingArea;
        Top=work.Top+Math.Max(0,(work.Height-Height)/2);
        if(work.Right-area.Right>=Width+6) Left=area.Right+6;
        else if(area.Left-work.Left>=Width+6) Left=area.Left-Width-6;
        else WindowState=FormWindowState.Minimized;
        ResumeLayout();
    }
    void RestoreLayout()
    {
        if(home.IsEmpty) return;
        SuspendLayout();
        WindowState=FormWindowState.Normal;
        Bounds=home;
        home=Rectangle.Empty;
        foreach(var entry in layout)
        {
            entry.Key.Bounds=entry.Value;
            entry.Key.Visible=true;
        }
        low.TextAlign=ContentAlignment.MiddleRight;
        modelLine.TextAlign=ContentAlignment.MiddleRight;
        overlayCheck.Visible=false;
        ResumeLayout();
    }
    void Stop()
    {
        ResetRoom();
        ResetPause();
        timer.Stop();
        watch.Reset();
        CloseOverlay();
        feed=null;
        // An unfinished clip is discarded: only complete 20 s clips are saved.
        clip=null;
        RestoreLayout();
        ClearFrame();
        reveal.Checked=false;
        if(result.Alert)
        {
            result.Found=false;
            tracking.Text=low.Text=still.Text="—";
            modelLine.Text=model==null ? "Rules only" : "—";
            source.Text="STOPPED";
            rate.Text="";
            notice.Text="Monitoring stopped with a pending check-in. Acknowledge to reset.";
            ControlsForRun(false);
            preview.Invalidate();
            return;
        }
        result=new Result();
        simulation=true;
        demoFloor=double.NaN;
        frame=Scenarios.Frame(0,0);
        source.Text="DEMO PREVIEW";
        rate.Text="";
        state.ForeColor=Color.White;
        state.Text="Ready";
        advice.Text="Select the Rainbow image in TopView or run a simulated scenario. Keep the full body and floor in view.";
        tracking.Text=low.Text=still.Text="—";
        modelLine.Text=model==null ? "Rules only" : "—";
        notice.Text=(model==null ? modelNotice+"  " : "")+
            "Set Floor % to the top edge of the floor. The dashed line marks that height in the image.";
        ControlsForRun(false);
        preview.Invalidate();
    }
    void SelectFeed()
    {
        Hide();
        Rectangle area=Rectangle.Empty;
        string problem=null;
        // Finds the image inside TopView by itself. Shift+click, or a failed search, lets the user drag a box instead.
        if((ModifierKeys & Keys.Shift)==0) area=TopViewFinder.Find(out problem);
        bool found=!area.IsEmpty;
        if(area.IsEmpty)
            using(var picker=new CropPicker { Hint=problem })
                if(picker.ShowDialog()==DialogResult.OK) area=picker.Selection;
        if(!area.IsEmpty) DockBeside(area);
        Show();
        if(area.IsEmpty) return;
        try
        {
            feed=new TopViewFeed(area);
            string roomProblem;
            room=RoomTemperature.Find(feed.WindowBounds,out roomProblem);
            Start(false);
            if(found) notice.Text="Found the TopView image automatically. If the box is wrong, stop and Shift+click Select to drag it by hand.  "+notice.Text;
        }
        catch(Exception ex) { Fail(ex.Message); }
    }
    void ClearPlayback()
    {
        foreach(Bitmap b in playFrames) b.Dispose();
        playFrames.Clear();
        playTimes.Clear();
        playBlobs.Clear();
    }
    // Decodes the whole recording first, so playback runs at the recorded speed.
    bool LoadRecording()
    {
        string folder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"thermalFallData");
        using(var dialog=new OpenFileDialog { Filter="TopView recordings (*.mp4)|*.mp4", Title="Play a recording",
            InitialDirectory=Directory.Exists(folder) ? folder : "" })
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK) return false;
            ClearPlayback();
            Cursor=Cursors.WaitCursor;
            try
            {
                double first=double.NaN;
                VideoClips.Decode(dialog.FileName,(time,bitmap)=>
                {
                    if(double.IsNaN(first)) first=time;
                    playTimes.Add(time-first);
                    playBlobs.Add(Detector.Detect(bitmap));
                    playWidth=bitmap.Width;
                    playHeight=bitmap.Height;
                    playFrames.Add(new Bitmap(bitmap,Math.Max(1,bitmap.Width/2),Math.Max(1,bitmap.Height/2)));
                });
            }
            catch(Exception ex)
            {
                ClearPlayback();
                notice.Text="Could not read the recording: "+ex.Message;
                return false;
            }
            finally { Cursor=Cursors.Default; }
            if(playFrames.Count==0) { notice.Text="The recording has no video frames."; return false; }
            playName=Path.GetFileNameWithoutExtension(dialog.FileName);
            return true;
        }
    }
    void RunDemo()
    {
        demoIndex=scenario.SelectedIndex;
        playing=scenario.SelectedItem as string==PlayItem;
        if(playing && !LoadRecording()) { playing=false; return; }
        Start(true);
    }
    void Start(bool simulated)
    {
        simulation=simulated;
        clip=null;
        demoFloor=double.NaN;
        if(simulation && playing) demoFloor=VideoClips.Floor;
        else if(simulation)
        {
            Episode episode=Scenarios.EpisodeFor(demoIndex);
            if(episode!=null) demoFloor=episode.Floor;
        }
        detector=NewDetector(ActiveFloor);
        result=new Result();
        samples=0;
        lastRate=0;
        history.Clear();
        alertSaved=false;
        ResetPause();
        source.Text=playing && simulation ? "RECORDING" : simulation ? "SIMULATED INPUT" : "TOPVIEW   /   LIVE";
        playNext=0;
        string rules=model==null ? "  Rules only (no trained model)." : "";
        notice.Text=playing && simulation ? "Playing "+playName+" through the live detector. Floor line "+(demoFloor*100).ToString("F0")+" % (calibrated for this camera)."+rules :
            simulation ? (double.IsNaN(demoFloor) ? "Demo only. The same detector runs on the live TopView image." :
                "Demo only. Generated scenario; its floor line is "+(demoFloor*100).ToString("F0")+" %. The same detector runs live.")+rules :
            "Local sound only. If another window covers TopView, monitoring pauses and resumes by itself. Use the preview to align the dashed line with the top of the floor."+rules;
        ControlsForRun(true);
        watch.Restart();
        timer.Start();
        SyncOverlay();
        TickFrame();
    }
    void Acknowledge()
    {
        detector.Acknowledge();
        reminder.Stop();
        emailWait.Stop();
        result.Alert=false;
        result.Muted=true;
        if(!timer.Enabled || simulation) { Stop(); return; }
        UpdateStatus();
    }
    void RefreshEmail()
    {
        emailOn=EmailAlert.Load()!=null;
        footer.Text="Research prototype    /    "+(emailOn ? "Email if unanswered" : "Local sound only")+"    /    No emergency calls";
    }
    void ShowEmailSettings()
    {
        using(var dialog=new EmailDialog()) dialog.ShowDialog(this);
        RefreshEmail();
    }
    void SendEmail()
    {
        EmailAlert.Settings settings=EmailAlert.Load();
        string text="Nobody pressed I'm OK for "+EmailAlert.WaitSeconds+" s. Please check on the person. Why: "+emailReason+".";
        System.Threading.ThreadPool.QueueUserWorkItem(delegate {
            string problem=EmailAlert.Send(settings,"ThermaFall: check on person",text);
            try { BeginInvoke((Action)delegate { notice.Text=problem==null ? "Email alert sent." : "Email alert NOT sent: "+problem; }); }
            catch(InvalidOperationException) { } // window already closed
        });
    }
    void Fail(string message)
    {
        ResetRoom();
        ResetPause();
        timer.Stop();
        CloseOverlay();
        ClearFrame();
        feed=null;
        clip=null;
        reveal.Checked=false;
        RestoreLayout();
        WindowState=FormWindowState.Normal;
        if(!result.Alert) System.Media.SystemSounds.Hand.Play();
        result.Found=false;
        rate.Text="";
        source.Text="INPUT UNAVAILABLE";
        state.ForeColor=Coral;
        state.Text=result.Alert ? "Check-in pending" : "Monitoring paused";
        advice.Text=message;
        tracking.Text=low.Text=still.Text="—";
        modelLine.Text=model==null ? "Rules only" : "—";
        notice.Text="Coverage lost. Check the camera before selecting the TopView image again.";
        ControlsForRun(false);
        preview.Invalidate();
    }
    void UpdateStatus()
    {
        tracking.Text=!result.Found ? "None" : result.Low ? "Low" : "In view";
        low.Text=(simulation ? "" : "Low   ")+result.LowSeconds.ToString("F1")+" s";
        still.Text=(simulation ? "" : "Still   ")+result.StillSeconds.ToString("F1")+
            (result.Low && result.StillLimit>0 ? " / "+result.StillLimit.ToString("F0") : "")+" s";
        string probabilities=model==null ? "Rules only" : !result.ModelReady ? "Warming up" :
            "fall "+(result.PFall*100).ToString("F0")+"% · rest "+(result.PRest*100).ToString("F0")+"% · settled "+(result.PUnseen*100).ToString("F0")+"%";
        modelLine.Text=(simulation ? "" : "Model   ")+probabilities;
        floor.Enabled=!simulation && !result.Alert && clip==null;
        acknowledge.Visible=acknowledge.Enabled=result.Alert;
        pause.Enabled=!result.Alert;
        pause.Visible=!result.Alert || home.IsEmpty;
        if(result.Alert)
        {
            state.Text=simulation ? "Demo check-in" : "Check on person";
            state.ForeColor=Coral;
            advice.Text="Why: "+(result.Reason.Length>0 ? result.Reason : "check-in pending")+". Check on the person. "+(!simulation && emailOn ?
                "An email is sent if nobody presses I'm OK within "+EmailAlert.WaitSeconds+" s." : "This alert sounds on this laptop only.");
            if(!simulation && !alertSaved)
            {
                SaveAlert();
                if(emailOn) { emailReason=result.Reason; emailWait.Start(); }
                if(lastAlertFile!=null) notice.Text="Saved the last 40 s of box numbers (no images) to "+lastAlertFile;
            }
            if(!reminder.Enabled)
            {
                System.Media.SystemSounds.Exclamation.Play();
                if(!simulation)
                {
                    reminder.Start();
                    WindowState=FormWindowState.Normal;
                    BringToFront();
                }
            }
        }
        else if(result.Muted)
        {
            alertSaved=false;
            state.Text="Acknowledged";
            state.ForeColor=Amber;
            advice.Text="Alerts paused until an upright target returns. Stop and restart monitoring to reset manually.";
        }
        else if(result.Low)
        {
            if(result.Sudden)
            {
                state.Text="Sudden fall";
                state.ForeColor=Coral;
                advice.Text="Fast drop to the floor. A check-in sounds after "+Detector.SuddenConfirm.ToString("F1")+" s unless the person gets up.";
            }
            else if(result.Verdict==Detector.FallLike)
            {
                state.Text="Possible fall";
                state.ForeColor=Amber;
                advice.Text="The way down looked like a fall. A check-in sounds after "+Detector.SlowFallSeconds.ToString("F0")+" s on the floor unless the person gets up.";
            }
            else if(result.Verdict==Detector.Intentional)
            {
                state.Text="Resting";
                state.ForeColor=Calm;
                advice.Text="Looks like a deliberate lie-down. Check-in only after "+(Rest/60).ToString("F0")+
                    " minutes of stillness on the floor.";
            }
            else
            {
                state.Text="Low posture";
                state.ForeColor=Amber;
                advice.Text="No sign of a fall. A check-in sounds after "+(result.StillLimit>=120 ? (result.StillLimit/60).ToString("F0")+" minutes" : result.StillLimit.ToString("F0")+" seconds")+" without moving on the floor.";
            }
        }
        else
        {
            state.Text=result.Found ? "Tracking" : "No target";
            state.ForeColor=result.Found ? Mint : Amber;
            advice.Text=result.Found ? "Watching for a rapid drop followed by a low posture, or extended stillness near the floor." :
                "No clear warm silhouette. Check the framing if someone is in the room.";
        }
    }
    void TickFrame()
    {
        try
        {
            if(paused) return;
            double now=watch.Elapsed.TotalSeconds;
            ClearFrame();
            string blocked=null;
            if(!simulation)
            {
                blocked=WindowState!=FormWindowState.Minimized && Bounds.IntersectsWith(feed.Area) ?
                    "This window overlaps the TopView image. Move it aside." : feed.Blocked();
                if(blocked!=null) { ShowHidden(now,blocked); return; }
                if(!double.IsNaN(hiddenSince)) Unhide();
            }
            if(simulation && playing)
            {
                // Feed every recorded frame up to now, in order, as the live monitor would have seen them.
                while(playNext<playTimes.Count && playTimes[playNext]<=now)
                {
                    result=detector.Observe(playTimes[playNext],playBlobs[playNext],playWidth,playHeight,true);
            result.Outline=playBlobs[playNext].Outline;
                    playNext++;
                }
                frame=new Bitmap(playFrames[Math.Max(0,playNext-1)]);
            }
            else frame=simulation ? Scenarios.Frame(demoIndex,now) : feed.Read(now);
            if(simulation && playing) { }
            else if(simulation || frame==null)
            {
                if(clip!=null) clip.Add(now,new Blob(),1);
                result=detector.Step(frame,now);
            }
            else
            {
                // Detect once; the same blob feeds the detector and, while recording, the clip.
                Blob blob=Detector.Detect(frame);
                double aspect=(double)frame.Width/frame.Height;
                if(clip!=null) clip.Add(now,blob,aspect);
                result=detector.Observe(now,blob,frame.Width,frame.Height,true);
            result.Outline=blob.Outline;
                Remember(now,blob,aspect);
                CheckRoom(now,blob);
            }
            if(clip!=null) UpdateClip();
            samples++;
            if(now-lastRate>=1)
            {
                rate.Text=(samples/(now-lastRate)).ToString("F1")+" fps"+(double.IsNaN(roomCelsius) ? "" : "  ·  room "+RoomTemperature.Format(roomCelsius,false));
                rate.ForeColor=coldReadings>=2 ? Coral : Muted;
                lastRate=now;
                samples=0;
            }
            UpdateStatus();
            if(overlay!=null) overlay.Draw(result,ActiveFloor,state.Text,state.ForeColor);
            preview.Invalidate();
            bool ended=playing ? playNext>=playTimes.Count : now>=30;
            if(simulation && (ended || result.Alert))
            {
                timer.Stop();
                ControlsForRun(false);
                rate.Text="Finished";
                string verdict=!result.Low ? "not on the floor at the end" : result.Verdict==Detector.FallLike ? "possible fall" :
                    result.Verdict==Detector.Intentional ? "deliberate lie-down (resting)" : "low posture, unclear how it started";
                notice.Text=playing ? (result.Alert ? "Recording reached a check-in. Acknowledge to reset." :
                    "Recording ended ("+playTimes[playTimes.Count-1].ToString("F1")+" s): "+verdict+". No check-in yet.") :
                    result.Alert ? "Demo complete. Acknowledge the check-in to reset." :
                    "Demo complete. No local check-in was triggered.";
            }
        }
        catch(Exception ex) { Fail(ex.Message); }
    }
    // TopView is out of sight: nothing can be read, so the detector gets a missing frame. A gap of
    // more than a second makes it drop the track, so what happens out of sight can never look like
    // a sudden drop when the image returns. A pending check-in stays pending.
    void ResetRoom()
    {
        room=null;
        roomCelsius=double.NaN;
        roomNext=0;
        coldReadings=0;
        coldWarned=false;
        rate.ForeColor=Muted;
    }
    // Warns once when two readings in a row (about 30 s) are below the WHO minimum. It is a warning, not a
    // check-in: it does not repeat, and it clears when the room warms up.
    void CheckRoom(double now, Blob blob)
    {
        if(room==null || now<roomNext) return;
        roomNext=now+15;
        double celsius;
        string problem;
        bool ok;
        try { ok=room.Measure(frame,blob.Found ? blob.Box : RectangleF.Empty,out celsius,out problem); }
        catch(Exception) { ok=false; celsius=double.NaN; }
        if(!ok) { roomCelsius=double.NaN; return; }
        roomCelsius=celsius;
        if(celsius>=RoomTemperature.ColdCelsius+.5) { coldReadings=0; coldWarned=false; return; }
        if(celsius<RoomTemperature.ColdCelsius) coldReadings++;
        if(coldReadings>=2 && !coldWarned)
        {
            coldWarned=true;
            System.Media.SystemSounds.Asterisk.Play();
            notice.Text="Cold room: about "+RoomTemperature.Format(celsius,false)+" ("+RoomTemperature.Format(celsius,true)+
                "). The WHO recommends at least 18 °C (64 °F) indoors; cold homes raise health risks for older adults. The camera measures surfaces, so this is approximate.";
        }
    }
    void ShowHidden(double now, string why)
    {
        if(double.IsNaN(hiddenSince))
        {
            hiddenSince=now;
            if(clip!=null) { clip=null; notice.Text="Training clip discarded: TopView went out of sight."; }
            if(overlay!=null) overlay.Visible=false;
        }
        result=detector.Step(null,now);
        UpdateStatus();
        rate.Text="waiting";
        if(!result.Alert)
        {
            int s=(int)(now-hiddenSince);
            state.Text="Not watching";
            state.ForeColor=Amber;
            advice.Text=why+" Monitoring resumes by itself when the image is visible again ("+(s/60)+":"+(s%60).ToString("00")+" so far).";
        }
        tracking.Text="—";
        preview.Invalidate();
    }
    void Unhide()
    {
        hiddenSince=double.NaN;
        if(overlay!=null) overlay.Visible=true;
        notice.Text="TopView is visible again. Monitoring resumed.";
    }
    void ResetPause()
    {
        paused=false;
        pause.Text="Pause";
        hiddenSince=double.NaN;
    }
    void TogglePause()
    {
        if(!timer.Enabled || result.Alert) return;
        paused=!paused;
        pause.Text=paused ? "Resume" : "Pause";
        if(paused)
        {
            // Demos and recordings freeze in place. Live time keeps running, so the gap is seen on resume.
            if(simulation) watch.Stop();
            if(clip!=null) clip=null;
            if(overlay!=null) overlay.Visible=false;
            ControlsForRun(true);
            record.Enabled=false;
            rate.Text="paused";
            state.Text="Paused";
            state.ForeColor=Amber;
            advice.Text=simulation ? "Press Resume to continue the demo." : "Not watching for falls. Press Resume to continue monitoring.";
            notice.Text=simulation ? "Demo paused." : "Monitoring paused by you. No check-ins while paused.";
        }
        else
        {
            if(simulation) watch.Start();
            if(overlay!=null && double.IsNaN(hiddenSince)) overlay.Visible=true;
            ControlsForRun(true);
            notice.Text=simulation ? "Demo resumed." : "Monitoring resumed. Tracking starts fresh.";
            TickFrame();
        }
    }
    void StartClip()
    {
        if(!timer.Enabled || simulation || clip!=null || paused || !double.IsNaN(hiddenSince)) return;
        clipLabel=Math.Max(0,recordLabel.SelectedIndex);
        clip=new Recordings.Clip(clipLabel,FloorFraction);
        notice.Text="Recording “"+Recordings.Labels[clipLabel]+"”: "+ClipSeconds.ToString("F0")+" s left. Numbers only, no image.";
        ControlsForRun(true);
    }
    void UpdateClip()
    {
        string name=Recordings.Labels[clipLabel];
        if(clip.Seconds<ClipSeconds)
        {
            notice.Text="Recording “"+name+"”: "+Math.Ceiling(ClipSeconds-clip.Seconds).ToString("F0")+
                " s left. Numbers only, no image.";
            return;
        }
        Recordings.Clip done=clip;
        clip=null;
        try
        {
            done.Save();
            notice.Text="Saved clip ("+Recordings.Count(clipLabel)+" in “"+name+"”). Run --train to include it.";
        }
        catch(Exception ex) { notice.Text="Could not save the clip: "+ex.Message; }
        ControlsForRun(true);
    }

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        if(args.Length>0 && args[0]=="--test")
            return Checks.Run(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"thermalFallData"));
        if(args.Length>0 && args[0]=="--train") return Training.Train(args);
        if(args.Length>0 && args[0]=="--evaluate") return Training.Evaluate();
        if(args.Length>1 && args[0]=="--sheet") return Training.Sheet(args);
        if(args.Length>0 && args[0]=="--bench") return Training.Bench(args);
        if(args.Length>0 && args[0]=="--videos") return VideoClips.Run(args);
        Application.Run(new MonitorWindow());
        return 0;
    }
}
