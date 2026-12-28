using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

// Optional email when a live check-in goes unanswered. Off until the user fills in the settings window.
// Only a short text is sent, never an image or motion data. It is sent from the user's own Gmail account.
// The app password is stored encrypted for this Windows user (DPAPI), outside cloud-synced folders.
static class EmailAlert
{
    public const int WaitSeconds = 30;
    static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ThermoCare","email-alert.txt");

    public sealed class Settings { public string To, From, Password; }

    // Null when email alerts are off.
    public static Settings Load()
    {
        try
        {
            if(!File.Exists(SettingsPath)) return null;
            string[] lines=File.ReadAllLines(SettingsPath);
            byte[] secret=ProtectedData.Unprotect(Convert.FromBase64String(lines[2]),null,DataProtectionScope.CurrentUser);
            return new Settings { To=lines[0], From=lines[1], Password=Encoding.UTF8.GetString(secret) };
        }
        catch(Exception) { return null; }
    }

    public static void Save(Settings s)
    {
        byte[] secret=ProtectedData.Protect(Encoding.UTF8.GetBytes(s.Password),null,DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
        File.WriteAllLines(SettingsPath,new[]{ s.To, s.From, Convert.ToBase64String(secret) });
    }

    public static void TurnOff() { if(File.Exists(SettingsPath)) File.Delete(SettingsPath); }

    // Blocks while sending, so call it off the window thread. Returns null on success, else what went wrong.
    public static string Send(Settings s, string subject, string body)
    {
        if(s==null) return "email alerts are off";
        string problem=null;
        for(int attempt=0;attempt<2;attempt++)
        {
            try
            {
                ServicePointManager.SecurityProtocol|=(SecurityProtocolType)3072; // TLS 1.2
                using(var mail=new MailMessage(s.From,s.To,subject,body))
                using(var smtp=new SmtpClient("smtp.gmail.com",587) { EnableSsl=true, Timeout=20000,
                    Credentials=new NetworkCredential(s.From,s.Password) })
                    smtp.Send(mail);
                return null;
            }
            catch(Exception ex)
            {
                problem=ex.Message+(ex.InnerException!=null ? " "+ex.InnerException.Message : "");
                System.Threading.Thread.Sleep(2000);
            }
        }
        return problem;
    }
}

sealed class EmailDialog : Form
{
    readonly TextBox to, from, password;
    readonly Label status;
    readonly Button save, off;

    TextBox Field(string name, int y)
    {
        Controls.Add(new Label { Text=name, Bounds=new Rectangle(20,y,400,22) });
        var box=new TextBox { Bounds=new Rectangle(20,y+24,400,28) };
        Controls.Add(box);
        return box;
    }

    public EmailDialog()
    {
        Text="Email alerts";
        Font=new Font("Segoe UI",15,GraphicsUnit.Pixel);
        AutoScaleMode=AutoScaleMode.None;
        ClientSize=new Size(440,390);
        FormBorderStyle=FormBorderStyle.FixedDialog;
        MaximizeBox=MinimizeBox=false;
        StartPosition=FormStartPosition.CenterParent;
        to=Field("Send alerts to (caregiver's email)",16);
        from=Field("Send from (a Gmail address)",80);
        password=Field("Gmail app password (not your normal password)",144);
        password.UseSystemPasswordChar=true;
        var help=new LinkLabel { Text="Create an app password (needs 2-Step Verification)", Bounds=new Rectangle(20,202,400,24) };
        help.LinkClicked+=delegate { System.Diagnostics.Process.Start("https://myaccount.google.com/apppasswords"); };
        Controls.Add(help);
        save=new Button { Text="Save and send test", Bounds=new Rectangle(20,238,200,40) };
        off=new Button { Text="Turn off", Bounds=new Rectangle(300,238,120,40) };
        status=new Label { Bounds=new Rectangle(20,290,400,90) };
        Controls.Add(save);
        Controls.Add(off);
        Controls.Add(status);
        EmailAlert.Settings s=EmailAlert.Load();
        if(s!=null) { to.Text=s.To; from.Text=s.From; password.Text=s.Password; }
        status.Text=s!=null ? "Email alerts are ON." : "Email alerts are off.";
        save.Click+=delegate { SaveAndTest(); };
        off.Click+=delegate {
            EmailAlert.TurnOff();
            password.Text="";
            status.Text="Email alerts are off. The saved password was deleted.";
        };
    }

    void SaveAndTest()
    {
        var s=new EmailAlert.Settings { To=to.Text.Trim(), From=from.Text.Trim(), Password=password.Text.Replace(" ","") };
        try
        {
            new MailAddress(s.To);
            new MailAddress(s.From);
            if(s.Password.Length==0) throw new FormatException();
            EmailAlert.Save(s);
        }
        catch(FormatException) { status.Text="Enter both email addresses and the app password."; return; }
        catch(ArgumentException) { status.Text="Enter both email addresses and the app password."; return; }
        save.Enabled=off.Enabled=false;
        status.Text="Sending a test email…";
        System.Threading.ThreadPool.QueueUserWorkItem(delegate {
            string problem=EmailAlert.Send(s,"ThermaFall test","Email alerts are working.");
            try
            {
                BeginInvoke((Action)delegate {
                    save.Enabled=off.Enabled=true;
                    status.Text=problem==null ? "Saved. Check the inbox (and spam) for the test email." : "Saved, but the test failed: "+problem;
                });
            }
            catch(InvalidOperationException) { } // dialog already closed
        });
    }
}
