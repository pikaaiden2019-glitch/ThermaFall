using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;

class Sentinel : Form {
 [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
 static string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ThermoCare","Clips");
 static string[] names={"Standing","Sitting","Lying","Crouching","Empty room","Simulated fall","Quick sit","Lie down"};
 PictureBox preview=new PictureBox();
 Label status=new Label(), count=new Label();
 ComboBox activity=new ComboBox();
 Button select,record,photo;
 Rectangle area;
 Timer timer=new Timer();
 Stopwatch watch=new Stopwatch();
 List<byte[]> frames=new List<byte[]>();
 bool recording;
 Button Make(string title,int x,int y,int width,Action action){
  Button b=new Button{Text=title,Left=x,Top=y,Width=width,Height=44,FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(30,49,66)};
  b.FlatAppearance.BorderSize=0; b.Click+=delegate{action();}; Controls.Add(b); return b;
 }
 void Caption(string title,int x,int y,int size){
  Controls.Add(new Label{Text=title,AutoSize=true,Left=x,Top=y,Font=new Font("Segoe UI",size,FontStyle.Bold)});
 }
 Sentinel(){
  Text="ThermoCare Sentinel  /  Dataset collector"; ClientSize=new Size(600,610);
  BackColor=Color.FromArgb(13,24,36); ForeColor=Color.White; Font=new Font("Segoe UI",11);
  FormBorderStyle=FormBorderStyle.FixedSingle; MaximizeBox=false; KeyPreview=true;
  Caption("ThermoCare Sentinel",26,20,21); Caption("DATASET COLLECTOR",362,35,10);
  preview.SetBounds(30,85,300,458); preview.BackColor=Color.Black; preview.SizeMode=PictureBoxSizeMode.Zoom; Controls.Add(preview);
  select=Make("Select TopView region",340,85,250,Choose);
  Caption("ACTIVITY   /   KEYS 1–8",340,163,10);
  activity.SetBounds(340,192,250,30); activity.DropDownStyle=ComboBoxStyle.DropDownList;
  for(int i=0;i<names.Length;i++) activity.Items.Add((i+1)+"   "+names[i]);
  Controls.Add(activity); activity.SelectedIndexChanged+=delegate{Counts();}; activity.SelectedIndex=0;
  count.SetBounds(340,235,260,60); Controls.Add(count);
  photo=Make("Take photo   [Space]",340,290,250,Photo); photo.Enabled=false;
  record=Make("Record 8 seconds   [R]",340,344,250,Toggle); photo.Enabled=record.Enabled=false;
  record.BackColor=Color.FromArgb(10,207,175); record.ForeColor=BackColor;
  Controls.Add(new Label{Left=340,Top=370,Width=252,Height=110,Text="Keep Rainbow selected in TopView. Keep the crop clear of other windows. Esc cancels video."});
  Make("Open local clips",340,499,250,delegate{Directory.CreateDirectory(root);Process.Start("explorer.exe","\""+root+"\"");});
  status.SetBounds(30,557,560,48); status.ForeColor=Color.Turquoise; Controls.Add(status);
  status.Text="Select only the thermal image in TopView. Keep this window beside it.";
  timer.Interval=40; timer.Tick+=delegate{TickFrame();};
  KeyDown+=delegate(object s,KeyEventArgs e){
   if(!Enabled)return;
   int n=e.KeyValue-49;
   if(n>=0 && n<8 && !recording)activity.SelectedIndex=n;
   else if((e.KeyCode==Keys.R && !recording && record.Enabled)||(e.KeyCode==Keys.Escape && recording))Toggle();
   else return;
   e.SuppressKeyPress=true;
  };
 }
 protected override bool ProcessCmdKey(ref Message msg,Keys key){
  if(key==Keys.Space && !activity.DroppedDown){if(photo.Enabled)Photo();return true;}
  return base.ProcessCmdKey(ref msg,key);
 }
 static string Snapshot(string dir,Image image){
  Directory.CreateDirectory(dir);
  string file=Path.Combine(dir,DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+".png");
  image.Save(file,ImageFormat.Png);
  return file;
 }
 void Photo(){
  TickFrame();
  if(!photo.Enabled || recording)return;
  try{
   string label=names[activity.SelectedIndex];
   string file=Snapshot(Path.Combine(root,label,"Photos"),preview.Image);
   Counts();status.Text="Saved "+label+"   /   "+Path.GetFileName(file);
  }catch(Exception ex){status.Text=ex.Message;}
 }
 void Counts(){
  string dir=Path.Combine(root,names[activity.SelectedIndex]);
  int n=Directory.Exists(dir)?Directory.GetFiles(dir,"*.avi",SearchOption.AllDirectories).Length:0;
  string photos=Path.Combine(dir,"Photos");
  int total=Directory.Exists(photos)?Directory.GetFiles(photos,"*.png").Length:0;
  count.Text=total+" photos   /   "+n+" clips\n"+(10*n)+" sampled images";
 }
 void Choose(){
  timer.Stop(); photo.Enabled=record.Enabled=false; Hide();
  using(Form overlay=new Form()){
   overlay.FormBorderStyle=FormBorderStyle.None; overlay.StartPosition=FormStartPosition.Manual;
   overlay.Bounds=SystemInformation.VirtualScreen; overlay.TopMost=true; overlay.BackColor=Color.Black;
   overlay.Opacity=.35; overlay.Cursor=Cursors.Cross;
   Point start=Point.Empty; Rectangle box=Rectangle.Empty;
   overlay.MouseDown+=delegate(object s,MouseEventArgs e){start=e.Location;};
   overlay.MouseMove+=delegate(object s,MouseEventArgs e){
    if(e.Button!=MouseButtons.Left)return;
    box=Rectangle.FromLTRB(Math.Min(start.X,e.X),Math.Min(start.Y,e.Y),Math.Max(start.X,e.X),Math.Max(start.Y,e.Y)); overlay.Invalidate();
   };
   overlay.Paint+=delegate(object s,PaintEventArgs e){e.Graphics.DrawRectangle(Pens.White,box);};
   overlay.MouseUp+=delegate{if(box.Width>=64 && box.Height>=64)area=overlay.RectangleToScreen(box);overlay.Close();};
   overlay.KeyDown+=delegate(object s,KeyEventArgs e){if(e.KeyCode==Keys.Escape)overlay.Close();};
   overlay.ShowDialog();
  }
  Show(); if(!area.IsEmpty)timer.Start();
 }
 void Toggle(){
  recording=!recording; photo.Enabled=!recording; select.Enabled=activity.Enabled=!recording;
  record.Text=recording?"Discard recording":"Record 8 seconds   [R]";
  frames.Clear();watch.Restart(); status.Text=recording?"Recording…":"Recording discarded";
 }
 void TickFrame(){
  bool blocked=WindowState!=FormWindowState.Minimized && Bounds.IntersectsWith(area);
  if(blocked){
   if(recording)Toggle(); photo.Enabled=record.Enabled=false;status.Text="Move this window clear of the selected region. Capture paused.";return;
  }
  if(!record.Enabled)status.Text="Preview active   /   "+area.Width+" × "+area.Height+"   /   Check the crop before recording.";
  record.Enabled=true; photo.Enabled=!recording;
  try{
   using(Bitmap src=new Bitmap(area.Width,area.Height)){
    using(Graphics g=Graphics.FromImage(src))g.CopyFromScreen(area.Location,Point.Empty,area.Size);
    Image old=preview.Image;preview.Image=new Bitmap(src);if(old!=null)old.Dispose();
   }
   if(!recording)return;
   using(MemoryStream m=new MemoryStream()){preview.Image.Save(m,ImageFormat.Jpeg); frames.Add(m.ToArray());}
   double seconds=watch.Elapsed.TotalSeconds;
   status.Text=String.Format("Recording   {0:F1} / 8 s     •     {1} frames",seconds,frames.Count);
   if(seconds<8)return;
   string path=SaveClip(Path.Combine(root,names[activity.SelectedIndex]),frames,seconds,area.Width,area.Height);
   Toggle(); Counts();status.Text="Saved "+Path.GetFileName(path)+"   /   1 video + 10 JPEGs";
  }catch(Exception ex){if(recording)Toggle(); timer.Stop();photo.Enabled=record.Enabled=false;status.Text="Capture stopped. "+ex.Message;MessageBox.Show(ex.Message);}
 }
 static string SaveClip(string parent,List<byte[]> data,double seconds,int width,int height){
  if(data.Count<10)throw new IOException("Too few frames captured.");
  string id=DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
  string dir=Path.Combine(parent,id);Directory.CreateDirectory(dir);
  for(int i=0;i<10;i++)File.WriteAllBytes(Path.Combine(dir,id+"_"+i+".jpg"),data[(2*i+1)*data.Count/20]);
  using(BinaryWriter w=new BinaryWriter(File.Create(Path.Combine(dir,id+".avi")))){
   Action<string> tag=s=>w.Write(System.Text.Encoding.ASCII.GetBytes(s));
   Action<int> num=x=>w.Write(x);
   int n=data.Count,rate=(int)Math.Round(n*1000/seconds);
   tag("RIFF");num(0);tag("AVI ");tag("LIST");num(192);tag("hdrl");
   tag("avih");num(56);foreach(int v in new int[]{1000000000/rate,0,0,16,n,0,1,0,width,height,0,0,0,0})num(v);
   tag("LIST");num(116);tag("strl");tag("strh");num(56);tag("vidsMJPG");
   foreach(int v in new int[]{0,0,0,1000,rate,0,n,0,-1,0,0,width+(height<<16)})num(v);
   tag("strf");num(40);num(40);num(width);num(height);num(1+(24<<16));tag("MJPG");num(width*height*3);
   for(int i=0;i<4;i++)num(0);
   tag("LIST");num(0);tag("movi");int offset=4;
   foreach(byte[] f in data){tag("00dc");num(f.Length);w.Write(f);if(f.Length%2==1)w.Write((byte)0);offset+=8+f.Length+f.Length%2;}
   w.Seek(216,SeekOrigin.Begin);num(offset);w.Seek(0,SeekOrigin.End);tag("idx1");num(n*16);offset=4;
   foreach(byte[] f in data){tag("00dc");num(16);num(offset);num(f.Length);offset+=8+f.Length+f.Length%2;}
   int size=(int)w.BaseStream.Length;w.Seek(4,SeekOrigin.Begin);num(size-8);
  }
  return dir;
 }
 [STAThread] static void Main(string[] args){
  if(args.Length==1 && args[0]=="--test"){
   var data=new List<byte[]>();
   using(Bitmap b=new Bitmap(288,384))using(Graphics g=Graphics.FromImage(b))
   for(int i=0;i<200;i++)using(MemoryStream m=new MemoryStream()){
    g.Clear(Color.Blue);g.FillEllipse(Brushes.Yellow,i,40,40,100);if(i==0)Snapshot("test-output",b);b.Save(m,ImageFormat.Jpeg);data.Add(m.ToArray());
   }
   SaveClip("test-output",data,8,288,384);return;
  }
  SetProcessDPIAware();Application.EnableVisualStyles();Application.Run(new Sentinel());
 }
}

