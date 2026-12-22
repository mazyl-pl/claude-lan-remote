// UI helpers shared by LanAgent and LanPanel.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LanRemote
{
    public static class Ui
    {
        public static readonly Color Green = Color.FromArgb(46, 160, 67);
        public static readonly Color Orange = Color.FromArgb(219, 137, 20);
        public static readonly Color Blue = Color.FromArgb(47, 111, 235);
        public static readonly Color Red = Color.FromArgb(218, 54, 51);
        public static readonly Font Mono = new Font("Consolas", 9f);
        public static readonly Font Body = new Font("Segoe UI", 9f);
        public static readonly Font BodyBold = new Font("Segoe UI", 9f, FontStyle.Bold);

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        // monitor-shaped icon; screen colour shows state, optional red dot = "being controlled right now"
        public static Icon MakeIcon(Color screen, bool dot, int size)
        {
            using (var bmp = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    float s = size / 32f;
                    using (var frame = new SolidBrush(Color.FromArgb(40, 44, 52)))
                    using (var fill = new SolidBrush(screen))
                    {
                        g.FillRectangle(frame, 2 * s, 4 * s, 28 * s, 19 * s);
                        g.FillRectangle(fill, 4 * s, 6 * s, 24 * s, 15 * s);
                        g.FillRectangle(frame, 13 * s, 23 * s, 6 * s, 4 * s);
                        g.FillRectangle(frame, 8 * s, 27 * s, 16 * s, 3 * s);
                    }
                    using (var pen = new Pen(Color.White, 2.2f * s))
                    {
                        // little "arrow" pointer on the screen
                        g.DrawLine(pen, 10 * s, 10 * s, 16 * s, 16 * s);
                        g.DrawLine(pen, 10 * s, 10 * s, 10 * s, 15 * s);
                        g.DrawLine(pen, 10 * s, 10 * s, 15 * s, 10 * s);
                    }
                    if (dot)
                        using (var red = new SolidBrush(Red))
                        using (var w = new Pen(Color.White, 1.5f * s))
                        {
                            g.FillEllipse(red, 19 * s, 0, 13 * s, 13 * s);
                            g.DrawEllipse(w, 19 * s, 0, 13 * s, 13 * s);
                        }
                }
                IntPtr h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return icon;
            }
        }

        public static TextBox LogBox()
        {
            var t = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = Mono,
                BackColor = Color.FromArgb(24, 26, 31),
                ForeColor = Color.FromArgb(214, 218, 224),
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                MaxLength = 0
            };
            return t;
        }

        public static void AppendLog(TextBox box, string text)
        {
            if (box.TextLength > 400000) box.Text = box.Text.Substring(box.TextLength - 200000);
            box.AppendText(text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }

        public static ListView DetailsList(params object[] columns)
        {
            var lv = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = false,
                Dock = DockStyle.Fill,
                Font = Body,
                BorderStyle = BorderStyle.None
            };
            for (int i = 0; i < columns.Length; i += 2) lv.Columns.Add((string)columns[i], (int)columns[i + 1]);
            return lv;
        }

        public static Button Btn(string text, EventHandler click)
        {
            var b = new Button { Text = text, AutoSize = true, Font = Body, Margin = new Padding(3), Padding = new Padding(6, 2, 6, 2) };
            b.Click += click;
            return b;
        }

        public static Label Header(string text)
        {
            return new Label { Text = text, Dock = DockStyle.Top, Height = 24, Font = BodyBold, Padding = new Padding(4, 5, 0, 0) };
        }

        public static string Ago(DateTime t)
        {
            var d = DateTime.Now - t;
            if (d.TotalSeconds < 60) return (int)d.TotalSeconds + " s temu";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " min temu";
            if (d.TotalHours < 24) return (int)d.TotalHours + " h temu";
            return t.ToString("yyyy-MM-dd HH:mm");
        }

        public static string LocalIps()
        {
            var list = new System.Collections.Generic.List<string>();
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !ua.Address.ToString().StartsWith("169.254."))
                        list.Add(ua.Address.ToString());
            }
            return list.Count == 0 ? "-" : string.Join(", ", list);
        }
    }
}
