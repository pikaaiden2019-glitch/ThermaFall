using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

partial class Remote
{
    enum VideoState { Idle, Starting, Recording, Stopping, Saving }
    readonly NumericUpDown duration = new NumericUpDown { Minimum=0, Maximum=86400 };
    readonly Color recordingColor = Color.FromArgb(193,45,61);
    VideoState videoState;
    HashSet<string> previousVideos;
    string recordingPath;
    bool stopRequested;
    long stopTime;
    Task<string> export;

    static bool IsMp4(string path)
    {
        return String.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase);
    }

    // TopView writes an mdat payload and a moov index. It can create an empty
    // file as soon as recording begins, well before the final index is written.
    static bool Finalized(Stream stream)
    {
        bool payload=false, indexFound=false;
        byte[] header=new byte[8];
        while(stream.Position<stream.Length)
        {
            long start=stream.Position;
            if(stream.Read(header,0,8)!=8) return false;
            long length=0;
            for(int i=0;i<4;i++) length=(length<<8)+header[i];
            string type=System.Text.Encoding.ASCII.GetString(header,4,4);
            if(length==1)
            {
                if(stream.Read(header,0,8)!=8) return false;
                length=0;
                for(int i=0;i<8;i++) length=(length<<8)+header[i];
            }
            if(length<stream.Position-start || length>stream.Length-start) return false;
            if(length>stream.Position-start)
            {
                if(type=="mdat") payload=true;
                if(type=="moov") indexFound=true;
            }
            stream.Position=start+length;
        }
        return payload && indexFound;
    }

    static bool IsComplete(string path)
    {
        try
        {
            using(var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                return Finalized(input);
        }
        catch(IOException) { return false; }
    }

    bool PrepareVideo()
    {
        previousVideos=new HashSet<string>(Directory.GetFiles(dir,"*.mp4").Where(IsMp4),
                                           StringComparer.OrdinalIgnoreCase);
        foreach(string path in previousVideos)
        {
            try
            {
                // Opening without sharing writes detects a recording already in progress.
                using(var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read)) {}
            }
            catch(IOException)
            {
                Finish("A video is still open for writing. Stop recording in TopView before starting a new clip.");
                return false;
            }
        }
        return true;
    }

    void ResetVideo()
    {
        videoState=VideoState.Idle;
        timer.Interval=40;
        previousVideos=null;
        recordingPath=null;
        stopRequested=false;
        export=null;
        duration.Enabled=true;
        trigger[1].Text="Start video";
        trigger[1].BackColor=Color.FromArgb(44,66,88);
        cancel.Text="Cancel   (Esc)";
    }

    void VideoStarted()
    {
        videoState=VideoState.Starting;
        clock.Restart();
        timer.Interval=100;
        timer.Start();
        ShowSignal("STARTING","Waiting for TopView to create an MP4",countdownColor,BackColor);
        status.Text="Keep TopView's video icon visible. Stop & save or Esc ends the clip.";
        trigger[1].BackColor=recordingColor;
        trigger[1].Enabled=true;
        trigger[1].Text="Stop && save";
        cancel.Text="Stop recording   (Esc)";
    }

    void RequestStop()
    {
        if(videoState!=VideoState.Starting && videoState!=VideoState.Recording) return;
        stopRequested=true;
        trigger[1].Enabled=cancel.Enabled=false;
        status.Text="Stopping as soon as TopView confirms the recording.";
    }

    void OnRemoteClosing(object sender,FormClosingEventArgs e)
    {
        if(videoState==VideoState.Idle || e.CloseReason!=CloseReason.UserClosing) return;
        e.Cancel=true;
        RequestStop();
    }

    void VideoError(string message)
    {
        Finish(message+" Check recording in TopView.");
        ShowSignal("CHECK VIDEO","Verify the recording indicator in TopView before retrying.",countdownColor,BackColor);
    }

    void PollVideo()
    {
        AdvanceVideo(clock.ElapsedMilliseconds,delegate { return ClickTarget(1,true); });
    }

    void AdvanceVideo(long elapsed,Func<string> stopClick)
    {
        if(videoState==VideoState.Saving)
        {
            if(!export.IsCompleted) return;
            if(export.IsFaulted)
            {
                Finish("Original kept in TopView. "+export.Exception.GetBaseException().Message);
                ShowSignal("COPY FAILED","Check the dataset folder.",countdownColor,BackColor);
                return;
            }
            string savedPath=export.Result;
            Finish("Saved in "+Path.GetDirectoryName(savedPath));
            ShowSignal("VIDEO SAVED",Path.GetFileName(savedPath),mint,BackColor);
            if(Visible) System.Media.SystemSounds.Asterisk.Play();
            return;
        }

        if(videoState==VideoState.Starting)
        {
            string[] fresh=Directory.GetFiles(dir,"*.mp4")
                .Where(f=>IsMp4(f) && !previousVideos.Contains(f)).ToArray();
            if(fresh.Length>1) { VideoError("More than one MP4 appeared."); return; }
            if(fresh.Length==0)
            {
                if(elapsed>=8000) VideoError("No new MP4 found. Check the video icon and TopView folder.");
                return;
            }
            recordingPath=fresh[0];
            videoState=VideoState.Recording;
        }

        if(!File.Exists(recordingPath))
        {
            VideoError("The new video disappeared.");
            return;
        }
        // A manual stop inside TopView must not toggle the camera back on.
        if(IsComplete(recordingPath))
        {
            BeginExport();
            return;
        }
        if(videoState==VideoState.Stopping)
        {
            if(elapsed-stopTime>=30000) VideoError("TopView has not finished the MP4.");
            return;
        }
        int limit=(int)duration.Value;
        if(stopRequested || (limit>0 && elapsed>=limit*1000L))
        {
            videoState=VideoState.Stopping;
            stopTime=elapsed;
            trigger[1].Enabled=cancel.Enabled=false;
            ShowSignal("STOPPING","Waiting for the finished MP4",countdownColor,BackColor);
            status.Text="TopView is finalizing the recording.";
            string error=stopClick();
            if(error!=null) VideoError(error);
            return;
        }

        TimeSpan time=TimeSpan.FromMilliseconds(elapsed);
        string elapsedText=String.Format("{0:00}:{1:00}:{2:00}",(int)time.TotalHours,time.Minutes,time.Seconds);
        ShowSignal("REC  "+elapsedText,limit==0 ? "Stop & save or press Esc" :
            "Automatic stop in "+Remaining(limit,elapsed)+" s",recordingColor,Color.White);
        status.Text=Path.GetFileName(recordingPath)+"   •   Recording in TopView";
    }

    void BeginExport()
    {
        videoState=VideoState.Saving;
        trigger[1].Enabled=cancel.Enabled=false;
        ShowSignal("SAVING","Copying the finished recording to your dataset",panelColor,Color.White);
        status.Text="Saving the MP4. Keep the remote open.";
        string original=recordingPath;
        string destination=Path.Combine(output,Path.GetFileName(label.Length==0 ? original : Named(original,label)));
        export=Task.Run(()=>ExportVideo(original,destination));
    }

    static string ExportVideo(string original,string destination)
    {
        if(String.Equals(original,destination,StringComparison.OrdinalIgnoreCase)) return original;
        if(File.Exists(destination)) throw new IOException("A video with that name already exists.");
        string temp=Path.Combine(Path.GetDirectoryName(destination),Guid.NewGuid().ToString("N")+".partial");
        try
        {
            using(var input=File.Open(original,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var outputFile=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                if(!Finalized(input)) throw new IOException("Incomplete video.");
                input.Position=0;
                input.CopyTo(outputFile);
            }
            File.Move(temp,destination);
            return destination;
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    // Exercise the same toggle and export logic without touching the desktop.
    bool TestVideo()
    {
        int stops=0;
        Func<string> stopClick=delegate { stops++; return null; };
        byte[] payload={0,0,0,9,109,100,97,116,1};
        byte[] trailer={0,0,0,9,109,111,111,118,1};
        label="walk";
        foreach(string mode in new[]{"manual","timed","external"})
        {
            duration.Value=mode=="timed" ? 3 : 0;
            if(!PrepareVideo()) return false;
            VideoStarted();
            AdvanceVideo(100,stopClick);
            if(videoState!=VideoState.Starting) return false;
            string file=Path.Combine(dir,mode+".mp4");
            using(var stream=File.Create(file))
            {
                stream.Write(payload,0,payload.Length);
                AdvanceVideo(400,stopClick);
                if(videoState!=VideoState.Recording) return false;
                if(mode=="manual") RequestStop();
                AdvanceVideo(3100,stopClick);
                AdvanceVideo(3200,stopClick);
                if(stops!=(mode=="manual"?1:2)) return false;
                stream.Write(trailer,0,trailer.Length);
            }
            AdvanceVideo(3400,stopClick);
            if(videoState!=VideoState.Saving || !export.Wait(5000)) return false;
            AdvanceVideo(3600,stopClick);
            if(videoState!=VideoState.Idle || signal.Text!="VIDEO SAVED") return false;
            if(!File.ReadAllBytes(Path.Combine(output,mode+"_walk.mp4")).SequenceEqual(payload.Concat(trailer))) return false;
        }
        if(!PrepareVideo()) return false;
        VideoStarted();
        AdvanceVideo(8100,stopClick);
        return stops==2 && videoState==VideoState.Idle && signal.Text=="CHECK VIDEO";
    }
}
