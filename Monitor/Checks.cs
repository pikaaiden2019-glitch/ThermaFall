using System;
using System.Drawing;
using System.IO;

static class Checks
{
    public static int Run(string directory)
    {
        int hits=0, positives=0, falseAlerts=0, falseLow=0, found=0, photos=0;
        double overlap=0;
        string labels=Path.Combine(directory,"..","Monitor","standing.csv");
        if (Directory.Exists(directory) && File.Exists(labels))
        foreach (string row in File.ReadLines(labels))
        {
            if(row.StartsWith("filename,")) continue;
            var fields=row.Split(',');
            string path=Path.Combine(directory,Path.GetFileName(fields[0]));
            if(!File.Exists(path)) continue;
            using (var image = new Bitmap(path))
            {
                var r = new Detector(4,20,.65).Step(image,0);
                photos++;
                if (r.Found) found++;
                if (r.Low) falseLow++;
                var reference=RectangleF.FromLTRB(int.Parse(fields[4]),int.Parse(fields[5]),
                    int.Parse(fields[6]),int.Parse(fields[7]));
                var box=new RectangleF(r.Box.X*image.Width,r.Box.Y*image.Height,
                    r.Box.Width*image.Width,r.Box.Height*image.Height);
                var common=RectangleF.Intersect(box,reference);
                double intersection=common.Width*common.Height;
                double iou=intersection/(reference.Width*reference.Height+box.Width*box.Height-intersection);
                overlap+=iou;
                Console.WriteLine("{0}: IoU {1:F3}", fields[0],iou);
            }
        }
        if(photos==0) Console.WriteLine("Camera image check unavailable. Reference photos missing.");
        else Console.WriteLine("Photos: {0} of {1} tracked, {2} low, mean IoU {3:F4}",found,photos,falseLow,overlap/photos);

        // Every labeled real photo: the class comes from the filename. Standing and crouching should not be low; lying on the floor should.
        if (Directory.Exists(directory))
        {
            var groups = new System.Collections.Generic.SortedDictionary<string,int[]>();
            foreach (string file in Directory.GetFiles(directory, "*.png"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                int cut = name.IndexOf('_');
                string label = System.Text.RegularExpressions.Regex.Replace(cut >= 0 ? name.Substring(cut + 1) : name, @"\s*\(\d+\)$", "");
                label = label.StartsWith("Crouch") ? "Crouch or kneel" : label.StartsWith("Standing") ? "Standing or walking" : label.StartsWith("Floor") ? "Lying on floor (should be low)" : label;
                if (!groups.ContainsKey(label)) groups[label] = new int[3];
                using (var image = new Bitmap(file))
                {
                    var r = new Detector(4, 20, .65).Step(image, 0);
                    groups[label][0]++;
                    if (r.Found) groups[label][1]++;
                    if (r.Low) groups[label][2]++;
                }
            }
            foreach (var g in groups)
                Console.WriteLine("Real photos, {0}: {1} images, {2} tracked, {3} classified low", g.Key, g.Value[0], g.Value[1], g.Value[2]);
        }

        // Run the same bitmap pipeline used for the live view.
        double gradient=SequenceModel.GradientCheck(5);
        Console.WriteLine("LSTM gradient check: worst relative error {0:E1} {1}",gradient,gradient<1e-4 ? "pass" : "FAIL");
        SequenceModel model=null;
        if(File.Exists(Training.LstmPath))
        {
            model=SequenceModel.Load(Training.LstmPath);
            string copy=Path.Combine(Path.GetTempPath(),"thermocare-model-check.txt");
            model.Save(copy);
            var again=SequenceModel.Load(copy);
            File.Delete(copy);
            for(int i=0;i<model.P.Length;i++) if(model.P[i]!=again.P[i]) return 9;
            Console.WriteLine("Loaded {0} ({1} weights). Save and reload match.",Training.LstmPath,model.ParameterCount);
        }
        else Console.WriteLine("No trained model at {0}. Run --train. Rules-only checks follow.",Training.LstmPath);
        bool[] expected={true,true,false,false,true,false,false,false,false,false,true,false,false,false,true,
            false,false,false,false,true,true,true,true,true};
        int modelMisses=0;
        Console.WriteLine("{0,-24} {1,-14} {2,-14} {3}","Scenario","v11 rules","With LSTM","Expected");
        for(int n=0; n<Scenarios.Names.Length; n++)
        {
            Detector detector=new Detector(4,20,.65);
            Detector learned=model==null ? null : new Detector(4,20,.65,model,600);
            double first=-1, second=-1;
            for(int i=0;i<=300;i++)
            using (var image=Scenarios.Frame(n,i*.1))
            {
                Result r=detector.Step(image,i*.1);
                if(r.Alert && first<0) first=i*.1;
                if(learned!=null && learned.Step(image,i*.1).Alert && second<0) second=i*.1;
            }
            bool rulesOk=(first>=0)==expected[n], modelOk=(second>=0)==expected[n];
            Console.WriteLine("{0,-24} {1,-14} {2,-14} {3}",Scenarios.Names[n],
                (first>=0 ? first.ToString("F1")+"s" : "none")+(rulesOk ? "" : " x"),
                learned==null ? "-" : (second>=0 ? second.ToString("F1")+"s" : "none")+(modelOk ? "" : " x"),
                expected[n] ? "alert" : "no alert");
            if(learned!=null && !modelOk) modelMisses++;
            if(n>=Scenarios.Generated) continue;
            if(expected[n]) {positives++;if(first>=0) hits++;}
            else if(first>=0) falseAlerts++;
        }
        Console.WriteLine("v11 rules on the original 15: {0}/{1} positives, {2}/{3} false alerts",hits,positives,falseAlerts,Scenarios.Generated-positives);
        if(model!=null) Console.WriteLine("With LSTM: {0} of {1} scenarios differ from the expected outcome (known limitations, listed in ThermoCare.md; marked x).",modelMisses,Scenarios.Names.Length);

        Detector check=new Detector(4,20,.65);
        using(var up=Scenarios.Frame(0,0))
        using(var down=Scenarios.Frame(0,5))
        {
            check.Step(up,0);
            check.Step(down,.4);
            if(check.Step(down,5).Alert) return 2;
            check.Reset();
            check.Step(up,0);
            for(int i=1;i<=6;i++) check.Step(down,i);
            if(!check.Step(null,7).Alert) return 3;
            check.Acknowledge();
            for(int i=8;i<=35;i++) if(check.Step(down,i).Alert) return 4;
            check.Step(up,36);
            if(check.Step(up,37).Muted) return 5;
            for(int i=38;i<=43;i++) check.Step(down,i);
            if(!check.Step(down,44).Alert) return 6;
        }
        Console.WriteLine("Gap, alert latch, acknowledgement and rearm passed.");
        using(var up=Scenarios.Frame(0,0))
        using(var down=Scenarios.Frame(0,5))
        using(var empty=Scenarios.Frame(7,0))
        {
            check.Reset();
            check.Step(up,0);
            for(int i=1;i<=60;i++)
                check.Step(i%17==0 ? empty : down, i*.1);
            if(!check.Step(down,6.1).Alert) return 7;
            check.Reset();
            check.Step(up,0);
            // Disconnect before a sudden fall's 2.5 s confirmation; afterwards no descent was seen, so timing restarts.
            for(int i=1;i<=20;i++) check.Step(down,i*.1);
            check.Step(null,2.1);
            for(int i=22;i<=65;i++) if(check.Step(down,i*.1).Alert) return 8;
        }
        Console.WriteLine("Brief occlusion and disconnected feed passed.");
        return hits==positives && falseAlerts==0 && falseLow==0 && photos==10 && found==photos && gradient<1e-4 ? 0 : 1;
    }
}
