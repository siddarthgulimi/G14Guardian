using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace G14Guardian
{
    // A small pop-up in the bottom-right corner that disappears by itself after a few seconds.
    // It never takes focus (so it can't knock you out of a game) and never goes into the Windows notification centre.
    public class Toast : Form
    {
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

        static Toast current;
        static readonly List<Action> held = new List<Action>();

        readonly Timer life = new Timer();
        readonly Action onClick;
        readonly string title, text;
        readonly Color stripe;

        // kind: "heat", "security", "reminder"
        public static void Pop(string kind, string title, string text, int severity, int seconds, bool quietWhileGaming, Action onClick)
        {
            Action show = () =>
            {
                if (current != null && !current.IsDisposed) current.Close();
                current = new Toast(title, text, severity, seconds, onClick);
                current.Show();
            };

            int state = 5;
            try { SHQueryUserNotificationState(out state); } catch { }
            // 2 = full-screen app, 3 = exclusive full-screen game, 4 = presentation mode
            bool gaming = state == 2 || state == 3 || state == 4;
            if (gaming && quietWhileGaming && (kind != "heat" || state == 3))
            {
                lock (held) { held.Add(show); if (held.Count > 3) held.RemoveAt(0); }
                return;
            }
            show();
        }

        // Called every few seconds: shows anything held back once the game is closed.
        public static void ReleaseHeld()
        {
            int state = 5;
            try { SHQueryUserNotificationState(out state); } catch { }
            if (state == 2 || state == 3 || state == 4) return;
            Action next = null;
            lock (held) { if (held.Count > 0) { next = held[0]; held.RemoveAt(0); } }
            if (next != null) next();
        }

        Toast(string title, string text, int severity, int seconds, Action onClick)
        {
            this.title = title; this.text = text; this.onClick = onClick;
            stripe = severity >= 2 ? Theme.Hot : severity == 1 ? Theme.Warm : Theme.Good;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Font = new Font("Segoe UI", 9.5f);
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            ClientSize = new Size(380, 86);

            life.Interval = Math.Max(2, seconds) * 1000;
            life.Tick += (s, e) => { life.Stop(); Close(); };
            Click += (s, e) => { var a = this.onClick; Close(); if (a != null) a(); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var wa = Screen.PrimaryScreen.WorkingArea;
            int margin = (int)(12 * DeviceScale());
            Location = new Point(wa.Right - Width - margin, wa.Bottom - Height - margin);
            life.Start();
        }

        float DeviceScale() { using (var g = CreateGraphics()) return g.DpiX / 96f; }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008;   // NOACTIVATE | TOOLWINDOW | TOPMOST
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float s = g.DpiX / 96f;
            using (var b = new SolidBrush(stripe)) g.FillRectangle(b, 0, 0, 5 * s, Height);
            using (var p = new Pen(Theme.Panel2)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            using (var bold = new Font("Segoe UI Semibold", 10.5f))
            using (var white = new SolidBrush(Color.White))
            using (var sub = new SolidBrush(Theme.Sub))
            {
                g.DrawString(title, bold, white, new RectangleF(16 * s, 9 * s, Width - 26 * s, 22 * s));
                g.DrawString(text, Font, sub, new RectangleF(16 * s, 32 * s, Width - 26 * s, Height - 36 * s));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) life.Dispose();
            base.Dispose(disposing);
        }
    }
}
