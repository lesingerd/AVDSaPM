using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using AVDSaPM.Core;

namespace AVDSaPM.UI
{
    /// <summary>
    /// --screenshots &lt;folder&gt;: renders every tab with redaction forced on, for documentation.
    /// The window is drawn off-screen with WM_PRINT, so nothing else on the desktop is captured.
    /// </summary>
    public static class Screenshots
    {
        public static int Run(Config cfg, string folder)
        {
            Redactor.Enabled = true;
            Directory.CreateDirectory(folder);
            var e = new Engine(Role.Agent, cfg);
            Program.CurrentEngine = e;
            e.Start();
            int wait = int.TryParse(Program.Value("--wait"), out int w) ? w : 90;
            Thread.Sleep(wait * 1000);
            Application.EnableVisualStyles();
            using (var f = new MainForm(e) { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, 0), ShowInTaskbar = false, Size = new Size(1360, 860) })
            {
                f.Show();
                Pump(1500);
                int i = 0;
                foreach (var p in f.Pages.ToList())
                {
                    f.Select(p);
                    Pump(2500);
                    f.RefreshCurrent();
                    Pump(800);
                    using (var bmp = new Bitmap(f.Width, f.Height))
                    {
                        f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                        var name = $"{++i:00}-{new string(p.Text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-').Replace("--", "-")}.png";
                        bmp.Save(Path.Combine(folder, name), ImageFormat.Png);
                    }
                }
                f.AllowClose = true;
                f.Close();
            }
            e.Stop("screenshots done");
            return 0;
        }

        private static void Pump(int ms)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(30); }
        }
    }
}
