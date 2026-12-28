using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

partial class Remote : Form {
 [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
 [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
 [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd,uint flag);
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
 [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h,out Rectangle r);
 [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
 [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
 [StructLayout(LayoutKind.Sequential)] struct MouseInput {
  public uint type;
  public MouseData mouse;
 }
 [StructLayout(LayoutKind.Sequential)] struct MouseData {
  public int x,y;
  public uint data,flags,time;
  public UIntPtr extra;
 }
 [DllImport("user32.dll")] static extern uint SendInput(uint count,MouseInput[] inputs,int size);
 static bool SendMouse(uint flags){
  var input=new MouseInput{mouse=new MouseData{flags=flags}};
  return SendInput(1,new[]{input},Marshal.SizeOf(typeof(MouseInput)))==1;
 }
 class Target {
  public Point point;
  public IntPtr window;
  public Rectangle bounds;
  public int pid;
 }
 static Target Locate(Point p){
  IntPtr child=WindowFromPoint(p), h=GetAncestor(child,2);
  int id; Rectangle bounds;
  if(h==IntPtr.Zero || GetWindowThreadProcessId(child,out id)==0 || !GetWindowRect(h,out bounds))return null;
  try{using(Process app=Process.GetProcessById(id))
   if(!String.Equals(app.ProcessName,"TopView",StringComparison.OrdinalIgnoreCase))return null;
  }catch{return null;}
  return new Target{point=p,window=h,bounds=bounds,pid=id};
 }
 TextBox suffix=new TextBox(), folder=new TextBox(), source=new TextBox();
 Button browse;
 int clicks,saved;
 bool pending;
 string label,dir,output;
 HashSet<string> before;
 string[] Images(){
  return Directory.GetFiles(dir).Where(f=>Regex.IsMatch(f,@"\.(jpe?g|png|bmp|tiff?)$",RegexOptions.IgnoreCase)).ToArray();
 }
 static string Named(string path,string tag){
  string stem=Path.GetFileNameWithoutExtension(path);
  if(Regex.IsMatch(stem,@"(?:^|[ _.-]|\d)[aA]$"))stem=stem.Substring(0,stem.Length-1);
  else stem+="_";
  return Path.Combine(Path.GetDirectoryName(path),stem+tag+Path.GetExtension(path));
 }
 void CancelRun(){
  if(videoState!=VideoState.Idle){
   RequestStop();
   return;
  }
  Finish("Cancelled. "+clicks+" clicks sent. Any pending save keeps its original name.");
 }
 void CheckSave(long elapsed){
  string[] fresh=Images().Where(f=>!before.Contains(f)).ToArray();
  if(fresh.Length>1){Finish("Multiple new images. Stopped without renaming them.");return;}
  if(fresh.Length==1 && elapsed>=500){
   string f=fresh[0];
   string name=Path.GetFileName(label.Length==0?f:Named(f,label));
   string dest=Path.Combine(output,name);
   try{
    using(var file=File.Open(f,FileMode.Open,FileAccess.Read,FileShare.None)){
     if(file.Length==0)throw new IOException();
    }
    if(!String.Equals(f,dest,StringComparison.OrdinalIgnoreCase)){
     if(File.Exists(dest)){Finish("Filename already exists. Stopped without overwriting.");return;}
     if(String.Equals(dir,output,StringComparison.OrdinalIgnoreCase))File.Move(f,dest);
     else File.Copy(f,dest,false);
    }
    saved++;pending=false;before=null;
    if(clicks==Total)Finish("Finished. "+Total+" photos saved.");
    savedUntil=elapsed+750;
    ShowSignal("PHOTO SAVED",saved+" of "+Total+" saved",mint,BackColor);
    if(Visible)System.Media.SystemSounds.Asterisk.Play();
    return;
   }catch(IOException){}
  }
  if(elapsed>15000)Finish("Click "+clicks+" did not produce a readable photo in the TopView photo folder. Check the camera button and source path.");
 }
 Target[] targets=new Target[2];
 Button[] setup=new Button[2], trigger=new Button[2];
 string[] names={"Photo","Video"};
 NumericUpDown delay=new NumericUpDown(), amount=new NumericUpDown(), interval=new NumericUpDown();
 int Total {get{return (int)amount.Value;}}
 Label status, signal, signalDetail;
 long savedUntil;
 readonly Color countdownColor=Color.FromArgb(255,204,96);
 readonly Color panelColor=Color.FromArgb(28,46,64);
 Button cancel;
 Timer timer=new Timer{Interval=40};
 Stopwatch clock=new Stopwatch();
 int index, seconds;
 bool learning;
 Color mint=Color.FromArgb(100,237,201);
 Label Caption(string s,int y,int height,int size){
  Label l=new Label{Text=s,Font=new Font("Segoe UI",size),Left=22,Top=y,Width=556,Height=height};
  Controls.Add(l);return l;
 }
 Button Make(string s,int x,int y,int w,Action action){
  Button b=new Button{Text=s,Left=x,Top=y,Width=w,Height=43,FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(44,66,88)};
  b.FlatAppearance.BorderSize=0;b.Click+=delegate{action();}; Controls.Add(b);return b;
 }
 Remote(){
  Text="ThermoCare  |  Photo and video remote  |  "+Path.GetFileNameWithoutExtension(typeof(Remote).Assembly.Location);
  Font=new Font("Segoe UI",11);
  FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;ClientSize=new Size(600,723);
  BackColor=Color.FromArgb(15,26,40);ForeColor=Color.White;
  signal=Caption("",14,72,38);
  signal.Font=new Font("Segoe UI",38,FontStyle.Bold);
  signal.TextAlign=ContentAlignment.MiddleCenter;
  signalDetail=Caption("",86,47,11);
  signalDetail.TextAlign=ContentAlignment.MiddleCenter;
  for(int i=0;i<2;i++){
   int k=i;
   setup[i]=Make("Set "+names[i]+" button",22,142+i*55,250,()=>Begin(k,true));
   trigger[i]=Make(i==0?"Start photos":"Start video",282,142+i*55,296,delegate{
    if(k==1 && videoState!=VideoState.Idle) RequestStop();
    else Begin(k,false);
   });
  }
  Caption("First click delay (sec)",255,34,11).Width=275;
  delay.SetBounds(303,252,275,35); delay.Minimum=0;delay.Maximum=600;delay.Value=5;Controls.Add(delay);
  Caption("File suffix",298,30,11).Width=128;
  suffix.SetBounds(155,296,423,30);suffix.MaxLength=60;Controls.Add(suffix);
  Caption("Dataset output folder",334,28,10);
  folder.SetBounds(22,366,450,32);Controls.Add(folder);
  browse=Make("Browse",478,360,100,delegate{
   using(var dlg=new FolderBrowserDialog()){dlg.Description="Choose your dataset output folder";if(dlg.ShowDialog()==DialogResult.OK)folder.Text=dlg.SelectedPath;}
  });
  folder.Text=Path.Combine(Path.GetDirectoryName(typeof(Remote).Assembly.Location),"thermalFallData");
  Caption("TopView photo and video folder",411,28,10);
  source.SetBounds(22,439,556,32);Controls.Add(source);
  source.Text=@"C:\Program Files\TOPDON\TopView\Photo";
  Caption("Number of photos",496,32,11).Width=275;
  Caption("Seconds between photos",535,32,11).Width=275;
  amount.SetBounds(303,493,275,32); interval.SetBounds(303,532,275,32);
  amount.Minimum=interval.Minimum=1; amount.Maximum=9999;interval.Maximum=3600;
  amount.ValueChanged+=delegate{trigger[0].Text="Start "+Total+(Total==1?" photo":" photos");};
  amount.Value=20;interval.Value=5;Controls.Add(amount);Controls.Add(interval);
  Caption("Video seconds (0 = manual)",573,32,11).Width=275;
  duration.SetBounds(303,571,275,32);
  Controls.Add(duration);
  status=Caption("",608,51,10);status.ForeColor=mint;
  cancel=Make("Cancel   (Esc)",22,661,556,CancelRun);
  timer.Tick+=delegate{UpdateTimer();};
  FormClosing+=OnRemoteClosing;
  Finish("Set the photo or video button to get started.");
 }
 void ShowSignal(string headline,string detail,Color background,Color foreground){
  signalDetail.UseMnemonic=false;
  signal.Text=headline;
  signalDetail.Text=detail;
  signal.BackColor=signalDetail.BackColor=background;
  signal.ForeColor=signalDetail.ForeColor=foreground;
 }
 void Finish(string message){
  ResetVideo();
  TopMost=false;
  ShowSignal("READY","Click Set, then hover over the TopView icon until the countdown ends.",panelColor,Color.White);
  pending=false;source.Enabled=folder.Enabled=suffix.Enabled=browse.Enabled=true;timer.Stop();clock.Reset();status.Text=message;cancel.Enabled=false;interval.Enabled=amount.Enabled=delay.Enabled=true;
  for(int i=0;i<2;i++){
   setup[i].Enabled=true;trigger[i].Enabled=targets[i]!=null;
   setup[i].Text=(targets[i]==null?"Set ":"Reset ")+names[i]+" button";
  }
 }
 void Begin(int i,bool calibrate){
  if(timer.Enabled)return;
  clicks=saved=0;
  savedUntil=0;
  label=calibrate?"":suffix.Text.Trim();
  if(!calibrate){
   dir=source.Text.Trim().Trim((char)34);
   output=folder.Text.Trim().Trim((char)34);
   if(!Directory.Exists(dir) || !Directory.Exists(output) || label.IndexOfAny(Path.GetInvalidFileNameChars())>=0){
    Finish("Check that both folders exist and that the suffix is valid.");return;
   }
   dir=Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
   output=Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar);
  }
  duration.Enabled=source.Enabled=folder.Enabled=suffix.Enabled=browse.Enabled=false;
  index=i;learning=calibrate;seconds=learning?5:(int)delay.Value;
  foreach(Button b in setup)b.Enabled=false;
  foreach(Button b in trigger)b.Enabled=false;
  interval.Enabled=amount.Enabled=delay.Enabled=false;cancel.Enabled=true;cancel.Focus();
  TopMost=true;
  clock.Restart();timer.Start();UpdateTimer();
 }
 static int Remaining(int total,long ms){return (int)Math.Max(0,(total*1000L-ms+999)/1000);}
 void UpdateTimer(){
  try{Step();}catch(Exception ex){
   if(videoState!=VideoState.Idle) VideoError(ex.Message);
   else Finish("Stopped. "+ex.Message);
  }
 }
 void Step(){
  if(videoState!=VideoState.Idle){
   if(GetAsyncKeyState(27)<0) RequestStop();
   PollVideo();
   return;
  }
  if(GetAsyncKeyState(27)<0){CancelRun();return;}
  if(pending){CheckSave(clock.ElapsedMilliseconds);return;}
  int left=Remaining(seconds,clock.ElapsedMilliseconds);
  string name=!learning && index==0?"Photo "+(clicks+1)+" / "+Total:names[index];
  if(left>0){
   if(clock.ElapsedMilliseconds>=savedUntil){
    string detail=learning?"HOVER OVER THE "+names[index].ToUpperInvariant()+" ICON":name.ToUpperInvariant()+"  •  GET READY";
    ShowSignal(left.ToString(),detail,countdownColor,BackColor);
   }
   status.Text=(learning?"Hover over TopView’s "+name+" icon. Saving position in ":name+" click in ")+left+" s";
   return;
  }
  timer.Stop();
  if(learning){
   Target t=Locate(Cursor.Position);
   if(t==null){Finish("Couldn’t find TopView under the pointer. Try Set again.");return;}
   targets[index]=t;
   Finish(index==1?"Video button set. Start with TopView idle. Use 0 seconds to stop manually.":name+" position saved. Ready to capture.");return;
  }
  if(index==0)before=new HashSet<string>(Images(),StringComparer.OrdinalIgnoreCase);
  else if(!PrepareVideo()) return;
  string problem=ClickTarget(index,false);
  if(problem!=null){Finish(problem);return;}
  if(index==0) PhotoSent();
  else VideoStarted();
 }
 string ClickTarget(int index,bool stopping){
  Target target=targets[index];
  Target current=Locate(target.point);
  if(current==null || current.window!=target.window || current.pid!=target.pid || current.bounds!=target.bounds){
   targets[index]=null;
   return "TopView moved or is covered. Set the icon again.";
  }
  SetForegroundWindow(current.window);
  if(!SetCursorPos(target.point.X,target.point.Y)){
   return "Windows could not move the mouse to the camera icon.";
  }
  System.Threading.Thread.Sleep(120);
  if(!stopping && GetAsyncKeyState(27)<0) return "Cancelled before the click.";
  Target underPointer=Locate(Cursor.Position);
  if(Cursor.Position!=target.point || underPointer==null || underPointer.window!=current.window){
   return "The pointer moved away from the icon. Try again.";
  }
  if(!SendMouse(2)){
   return "Windows blocked the press. Open this remote as administrator to match TopView.";
  }
  bool released;
  try{System.Threading.Thread.Sleep(75);}
  finally{released=SendMouse(4) || SendMouse(4);}
  return released ? null : "Windows blocked the button release. Check TopView.";
 }
 void PhotoSent(){
   clicks++;pending=before!=null;
   savedUntil=0;
   ShowSignal("CAPTURING","Photo "+clicks+" of "+Total,panelColor,Color.White);
   if(clicks==Total && !pending){Finish(Total+" clicks sent. Check photos in TopView.");return;}
   seconds=(int)interval.Value;clock.Restart();timer.Start();status.Text="Click "+clicks+" sent. "+saved+" saved.";
 }
 [STAThread] static int Main(string[] args){
  if(args.Length==1 && args[0]=="--test"){
   if(Named(@"C:\test\123_a.jpg","standing")!=@"C:\test\123_standing.jpg" || Named(@"C:\test\123.jpg","sit")!=@"C:\test\123_sit.jpg")return 2;
   if(Remaining(5,0)!=5 || Remaining(5,4999)!=1 || Remaining(5,5000)!=0 || Remaining(0,0)!=0 || Remaining(600,600001)!=0)return 1;
   using(var r=new Remote()){
    foreach(Control input in new Control[]{r.delay,r.suffix,r.amount,r.interval,r.folder,r.source})
     if(input.Width<275 || r.Controls.OfType<Label>().Any(l=>l.Bounds.IntersectsWith(input.Bounds)))return 6;
    r.dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString())).FullName;
    r.output=Directory.CreateDirectory(Path.Combine(r.dir,"export")).FullName;
    r.label="lying";
    for(int i=1;i<=20;i++){
     r.before=new HashSet<string>(r.Images());r.PhotoSent();
     string f=Path.Combine(r.dir,i+"_a.jpg");
     if(r.signal.Text!="CAPTURING")return 7;
     File.WriteAllText(f,"test");r.CheckSave(600);
     if(r.signal.Text!="PHOTO SAVED" || r.signalDetail.Text!=i+" of 20 saved")return 8;
     if(!File.Exists(Path.Combine(r.output,Path.GetFileName(Named(f,r.label)))) || !File.Exists(f) || r.timer.Enabled!=(i<20) || r.seconds!=5 && i<20)return 3;
    }
    r.clicks=0;r.label="";r.amount.Value=3;r.interval.Value=2;
    for(int j=1;j<=3;j++){r.PhotoSent();if(r.timer.Enabled!=(j<3) || r.seconds!=2)return 5;}
    r.clicks=0;r.PhotoSent();r.CancelRun();if(r.timer.Enabled)return 4;
    r.Begin(0,true);if(r.signal.Text!="5" || !r.TopMost)return 9;
    r.CancelRun();if(r.TopMost)return 10;
    if(!r.TestVideo())return 11;
    foreach(string f in Directory.GetFiles(r.output)) File.Delete(f);
    Directory.Delete(r.output);
    foreach(string f in Directory.GetFiles(r.dir)) File.Delete(f);
    Directory.Delete(r.dir);
   }
   return 0;
  }
  SetProcessDPIAware();Application.EnableVisualStyles();Application.Run(new Remote());return 0;
 }
}












