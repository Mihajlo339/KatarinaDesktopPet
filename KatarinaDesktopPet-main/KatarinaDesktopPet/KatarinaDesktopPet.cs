// KatarinaDesktopPet - the pixel-art Katarina who lives on your desktop.
// Same engine as TaskbarKatarina (layered window, routines, window perches), re-built around the new
// pixel-art sprite sheet. Builds with the C# compiler that ships with Windows (see build.bat). C# 5 syntax only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KatarinaDesktopPet
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (Mutex m = new Mutex(true, "KatarinaDesktopPet_single_instance", out first))
            {
                if (!first) return;
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                try { Application.Run(new PetForm()); }
                catch (Exception ex) { MessageBox.Show(ex.ToString(), "KatarinaDesktopPet stopped"); }
            }
        }
    }

    // Rows of assets\katarina_atlas.png (must match the atlas).
    //   Idle  : 4 standing frames (idle loop)
    //   Walk  : 4 frames, faces right
    //   Jump  : 0 rising, 1 falling, 2 landing / crouch
    //   Grab  : 0 screaming, 1 shocked arms up, 2 hanging calmly
    //   Dance : 0 daggers out, 1 spin, 2 dagger up, 3 cheer
    //   Sit   : 0 sitting, 1 hugging knees, 2 lying down, 3 sleeping
    //   Wave  : 0 waving, 1 talking, 2 yawn, 3 talking (mouth open)
    enum Anim { Idle, Walk, Jump, Grab, Dance, Sit, Wave }

    enum Posture { Standing, Sitting, Lying }

    // little effects that are drawn in code (so they are never mirrored)
    enum PKind { Heart, Z, Note, Anger, Bang, Question, Spark }

    class Particle
    {
        public PKind Kind;
        public float X, Y, Age, Life, Seed;
    }

    class PetForm : Form
    {
        // atlas cell, feet anchor, room above the cell (bubbles, icons) and on both sides
        const int CW = 162, CH = 174, AX = 81, BASE = 168, PAD = 64, SIDE = 48;
        static readonly int[] FrameCounts = { 4, 4, 3, 3, 4, 4, 4 };

        // sprites: [anim][frame], all facing right (or front); mirrored while drawing
        Bitmap[][] sprites;
        Bitmap atlas, canvas;
        float scale = 1f, dpi = 1f, size = 1.0f;

        // world state (x,y = point between the feet, in screen pixels)
        float x, y, lift;
        int facing = 1;
        Anim anim = Anim.Idle;
        int frame;
        float breath, wiggle, spin;
        Posture posture = Posture.Standing;
        IntPtr perch = IntPtr.Zero;     // window we are standing on, zero = taskbar
        Native.RECT perchRect;
        Rectangle area;                 // working area of the current monitor
        bool airborne;

        // behaviour
        readonly Stack<IEnumerator> routines = new Stack<IEnumerator>();
        readonly Random rng = new Random();
        readonly Stopwatch clock = Stopwatch.StartNew();
        double now, last;
        float dt;
        readonly List<Particle> particles = new List<Particle>();
        string bubbleText;
        double bubbleStart, bubbleUntil;
        int bubbleSerial;

        // mouse
        bool pressed, dragging;
        Point pressAt, lastCursor;
        float cursorSpeed, cvx, cvy;
        double chaseReadyAt = 20, lastClickAt;
        int quickClicks;

        // options
        bool chaseEnabled = true, climbEnabled = true, quiet = false, hiddenByUser = false;
        bool hiddenByFullscreen, menuOpen;
        double nextFullscreenCheck, nextTopmost;
        string lastRenderKey = "";

        System.Windows.Forms.Timer timer;
        NotifyIcon tray;
        ContextMenuStrip menu;

        static readonly string[] Greetings = { "Hello!", "Hi there!", "Hey, you.", "Miss me?", "Oh, hi!", "Need something?" };
        static readonly string[] Murmurs = { "Bored...", "So quiet in here.", "Anyone there?", "My daggers need polishing.", "Hmm.", "Nothing to cut today." };

        public PetForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "KatarinaDesktopPet";

            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;
            Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("katarina_atlas.png");
            if (s == null) throw new InvalidOperationException("katarina_atlas.png was not embedded. Run build.bat.");
            atlas = new Bitmap(s);

            LoadSettings();
            BuildSprites();

            area = Screen.PrimaryScreen.WorkingArea;
            x = area.Left + area.Width * 0.7f;
            y = area.Bottom;
            Bounds = new Rectangle((int)x, area.Bottom - canvas.Height, canvas.Width, canvas.Height);

            BuildMenu();
            tray = new NotifyIcon();
            tray.Icon = MakeIcon();
            tray.Text = "KatarinaDesktopPet";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { SetHidden(false); Start(ComeHere()); };

            lastCursor = Cursor.Position;
            timer = new System.Windows.Forms.Timer();
            timer.Interval = 15;
            timer.Tick += OnTick;
            timer.Start();
            Start(Hello("Hello!"));     // say hi on startup
        }

        // ------------------------------------------------------------ window setup

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW |
                              Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
                if (quiet) cp.ExStyle |= Native.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        void SetQuiet(bool value)
        {
            quiet = value;
            int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
            ex = value ? (ex | Native.WS_EX_TRANSPARENT) : (ex & ~Native.WS_EX_TRANSPARENT);
            Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, ex);
            if (value && !airborne && !dragging) Start(Nap(600));
            SaveSettings();
        }

        // ------------------------------------------------------------ sprites

        // Pixel art: when she is drawn bigger than the atlas, the frame is first enlarged with
        // nearest-neighbour by a whole factor and only then smoothed down to the exact size,
        // so the pixels stay crisp at any size and any Windows scaling.
        void BuildSprites()
        {
            scale = size * dpi;
            int w = (int)Math.Round(CW * scale), h = (int)Math.Round(CH * scale);
            int stage = scale > 1.001f ? (int)Math.Ceiling(scale) : 1;
            bool exact = Math.Abs(scale - 1f) < 0.001f;
            if (sprites != null)
                foreach (Bitmap[] a in sprites) foreach (Bitmap b in a) b.Dispose();

            sprites = new Bitmap[FrameCounts.Length][];
            for (int a = 0; a < FrameCounts.Length; a++)
            {
                sprites[a] = new Bitmap[FrameCounts[a]];
                for (int f = 0; f < FrameCounts[a]; f++)
                {
                    Bitmap right = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        if (stage > 1)
                        {
                            using (Bitmap big = new Bitmap(CW * stage, CH * stage, PixelFormat.Format32bppPArgb))
                            {
                                using (Graphics gb = Graphics.FromImage(big))
                                {
                                    gb.InterpolationMode = InterpolationMode.NearestNeighbor;
                                    gb.PixelOffsetMode = PixelOffsetMode.Half;
                                    gb.DrawImage(atlas, new Rectangle(0, 0, big.Width, big.Height),
                                        f * CW, a * CH, CW, CH, GraphicsUnit.Pixel, ia);
                                }
                                using (Graphics g = Graphics.FromImage(right))
                                {
                                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                    g.DrawImage(big, new Rectangle(0, 0, w, h),
                                        0, 0, big.Width, big.Height, GraphicsUnit.Pixel, ia);
                                }
                            }
                        }
                        else
                        {
                            using (Graphics g = Graphics.FromImage(right))
                            {
                                g.InterpolationMode = exact ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = exact ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
                                g.DrawImage(atlas, new Rectangle(0, 0, w, h), f * CW, a * CH, CW, CH, GraphicsUnit.Pixel, ia);
                            }
                        }
                    }
                    sprites[a][f] = right;
                }
            }
            if (canvas != null) canvas.Dispose();
            canvas = new Bitmap((int)Math.Round((CW + 2 * SIDE) * scale), (int)Math.Round((CH + PAD) * scale), PixelFormat.Format32bppArgb);
            lastRenderKey = "";
        }

        Icon MakeIcon()
        {
            using (Bitmap b = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    // head of the first idle frame
                    g.DrawImage(atlas, new Rectangle(0, 0, 32, 32), new Rectangle(AX - 52, 0, 104, 104), GraphicsUnit.Pixel);
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }

        // animations that have a facing direction; the front-facing ones are never mirrored
        static bool Directional(Anim a)
        {
            return a == Anim.Walk || a == Anim.Jump || a == Anim.Sit;
        }

        // ------------------------------------------------------------ main loop

        void OnTick(object sender, EventArgs e)
        {
            now = clock.Elapsed.TotalSeconds;
            dt = (float)Math.Min(0.05, now - last);
            last = now;

            if (now >= nextFullscreenCheck)
            {
                nextFullscreenCheck = now + 0.5;
                bool full = FullscreenAppActive();
                if (full != hiddenByFullscreen) { hiddenByFullscreen = full; ApplyVisibility(); }
            }
            if (hiddenByUser || hiddenByFullscreen) return;

            if (now >= nextTopmost && !menuOpen)
            {
                nextTopmost = now + 2;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }

            Point c = Cursor.Position;
            if (dt > 0)
            {
                float vx = (c.X - lastCursor.X) / dt, vy = (c.Y - lastCursor.Y) / dt;
                float v = (float)Math.Sqrt(vx * vx + vy * vy);
                cursorSpeed = cursorSpeed * 0.85f + v * 0.15f;
                cvx = cvx * 0.8f + vx * 0.2f;
                cvy = cvy * 0.8f + vy * 0.2f;
            }
            lastCursor = c;

            if (!dragging)
            {
                area = Screen.FromPoint(new Point((int)x, (int)y - 5)).WorkingArea;
                CheckSupport();
                MaybeNoticeCursor(c);
                StepRoutine();
            }
            else
            {
                // held up by the hair
                x = c.X; y = c.Y + 150 * scale;
                int f = cursorSpeed > 600 * dpi ? ((int)(now * 10) % 2 == 0 ? 0 : 1) : (cursorSpeed > 150 * dpi ? 1 : 2);
                Pose(Anim.Grab, f);
                wiggle = Math.Max(-12f, Math.Min(12f, -cvx / 100f));
            }
            UpdateParticles();
            Render();
        }

        static float Sq(float v) { return v * v; }

        void Start(IEnumerator routine)
        {
            routines.Clear();
            wiggle = 0; breath = 0; lift = 0; spin = 0;
            routines.Push(routine);
        }

        // Runs one step. A routine may yield another routine to run it first.
        void StepRoutine()
        {
            if (routines.Count == 0) routines.Push(airborne ? Fall(0, 0, false) : Choose());
            IEnumerator r = routines.Peek();
            if (!r.MoveNext()) { routines.Pop(); return; }
            IEnumerator child = r.Current as IEnumerator;
            if (child != null) routines.Push(child);
        }

        void CheckSupport()
        {
            if (airborne) return;
            if (perch == IntPtr.Zero) { y = area.Bottom; return; }
            Native.RECT r;
            bool ok = Native.IsWindow(perch) && Native.IsWindowVisible(perch) && !Native.IsIconic(perch)
                      && Native.FrameRect(perch, out r)
                      && r.Top == perchRect.Top && x >= r.Left && x <= r.Right;
            if (!ok) { perch = IntPtr.Zero; Start(Fall(0, 0, false)); airborne = true; }
        }

        void MaybeNoticeCursor(Point c)
        {
            if (!chaseEnabled || quiet || airborne || posture == Posture.Lying || now < chaseReadyAt) return;
            if (cursorSpeed > 1200 * dpi && Math.Abs(c.X - x) < 320 * scale && Math.Abs(c.Y - y) < 260 * scale)
            {
                chaseReadyAt = now + 45;
                if (rng.NextDouble() < 0.4) Start(Chase(6));
            }
        }

        // ------------------------------------------------------------ deciding what to do

        IEnumerator Choose()
        {
            if (quiet) return Nap(600);
            if (Native.IdleSeconds() > 180) return Nap(120);

            int roll = rng.Next(100);
            if (posture == Posture.Sitting)
            {
                if (roll < 30) return Rest(Range(4, 10));
                if (roll < 45) return Nap(Range(40, 120));
            }
            if (roll < 24) return Wander(0);
            if (roll < 31) return Wander(1);
            if (roll < 45) return Stand(Range(3, 8));
            if (roll < 56) return Rest(Range(6, 18));
            if (roll < 62) return Nap(Range(40, 150));
            if (roll < 66) return Yawn();
            if (roll < 71) return Practice();
            if (roll < 75) return DanceRoutine();
            if (roll < 79) return RandomEmote();
            if (roll < 82) return Hello(Pick(Greetings));
            if (roll < 85) return Murmur();
            if (roll < 88) return Dash(Range(MinX, Math.Max(MinX + 1, MaxX)));
            if (roll < 94 && climbEnabled) return Explore();
            if (roll < 96) return DeathLotus();
            if (chaseEnabled && now >= chaseReadyAt) { chaseReadyAt = now + 90; return Chase(6); }
            return Wander(0);
        }

        float Range(float a, float b) { return a + (float)rng.NextDouble() * (b - a); }
        string Pick(string[] list) { return list[rng.Next(list.Length)]; }

        float MinX { get { return (perch == IntPtr.Zero ? area.Left : Math.Max(area.Left, perchRect.Left)) + (perch == IntPtr.Zero ? 80 * scale : 50 * scale); } }
        float MaxX { get { return (perch == IntPtr.Zero ? area.Right : Math.Min(area.Right, perchRect.Right)) - (perch == IntPtr.Zero ? 80 * scale : 50 * scale); } }

        float ClampX(float v)
        {
            float lo = MinX, hi = MaxX;
            if (hi < lo) return (lo + hi) / 2;
            return Math.Max(lo, Math.Min(hi, v));
        }

        void Pose(Anim a, int f)
        {
            anim = a;
            frame = Math.Max(0, Math.Min(FrameCounts[(int)a] - 1, f));
        }

        void Say(string text, float seconds)
        {
            bubbleText = text;
            bubbleStart = now;
            bubbleUntil = now + seconds;
            bubbleSerial++;
        }

        // ------------------------------------------------------------ building blocks

        IEnumerator Hold(Anim a, int f, float seconds)
        {
            double end = now + seconds;
            Pose(a, f);
            while (now < end) yield return null;
        }

        IEnumerator Frames(Anim a, float each, params int[] order)
        {
            foreach (int f in order) yield return Hold(a, f, each);
        }

        // Always return to a neutral standing pose before doing something else.
        IEnumerator GetUp()
        {
            if (posture == Posture.Lying)
            {
                yield return Frames(Anim.Sit, 0.22f, 2, 1);
                posture = Posture.Sitting;
            }
            if (posture == Posture.Sitting)
            {
                yield return Frames(Anim.Sit, 0.18f, 0);
                posture = Posture.Standing;
            }
            Pose(Anim.Idle, 0);
        }

        IEnumerator SitDown()
        {
            if (posture == Posture.Sitting) yield break;
            yield return GetUp();
            yield return Hold(Anim.Sit, 0, 0.25f);
            posture = Posture.Sitting;
        }

        // standing about: the idle loop
        IEnumerator Stand(float seconds)
        {
            yield return GetUp();
            double end = now + seconds, t0 = now;
            while (now < end)
            {
                Pose(Anim.Idle, (int)((now - t0) / 0.22) % 4);
                yield return null;
            }
        }

        IEnumerator Rest(float seconds)
        {
            yield return SitDown();
            if (rng.Next(2) == 0) facing = Cursor.Position.X >= x ? 1 : -1;
            double end = now + seconds, swap = now + Range(2.5f, 6);
            int f = 0;
            while (now < end)
            {
                Pose(Anim.Sit, f);
                if (now >= swap) { f = rng.Next(2); swap = now + Range(2.5f, 6); }
                yield return null;
            }
        }

        // gait: 0 = walk, 1 = run (the walk cycle, faster and with a bounce)
        IEnumerator MoveTo(float targetX, int gait)
        {
            yield return GetUp();
            targetX = ClampX(targetX);
            if (Math.Abs(targetX - x) < 12 * scale) yield break;
            facing = targetX > x ? 1 : -1;
            float top = (gait == 1 ? 310f : 100f) * scale;
            float stride = (gait == 1 ? 34f : 15f) * scale;
            int n = FrameCounts[(int)Anim.Walk];
            float speed = top * 0.4f, phase = 0;
            // now and then she trips while running a long way
            bool willTrip = gait == 1 && !quiet && Math.Abs(targetX - x) > 380 * scale && rng.NextDouble() < 0.12;
            float tripX = x + (targetX - x) * Range(0.3f, 0.75f);
            while ((targetX - x) * facing > 1)
            {
                if (willTrip && (tripX - x) * facing <= 0) { willTrip = false; lift = 0; yield return Tumble(); speed = top * 0.4f; }
                speed = Math.Min(top, speed + top * 2.5f * dt);
                x += facing * Math.Min(speed * dt, Math.Abs(targetX - x));
                // the feet advance with the distance covered, so they do not skate
                phase += speed * dt / stride;
                Pose(Anim.Walk, ((int)phase) % n);
                // run = a real bounce; walk = a small weight shift on every step so she reads as stepping, not sliding
                lift = (float)Math.Abs(Math.Sin(phase * Math.PI / 2)) * (gait == 1 ? 7f : 2.5f) * scale;
                yield return null;
            }
            lift = 0;
            Pose(Anim.Idle, 0);
        }

        IEnumerator Wander(int gait)
        {
            float target = Range(MinX, Math.Max(MinX + 1, MaxX));
            yield return MoveTo(target, gait);
            yield return Stand(Range(0.6f, 2f));
        }

        // face-plant while running
        IEnumerator Tumble()
        {
            yield return Hold(Anim.Jump, 2, 0.12f);
            yield return Hold(Anim.Grab, 1, 0.35f);
            Say(Pick(new string[] { "Ow!", "Who put that there?!", "I meant to do that." }), 2.2f);
            yield return Hold(Anim.Sit, 0, 1.2f);
            posture = Posture.Sitting;
            yield return GetUp();
        }

        // shunpo-style blink dash along the current surface
        IEnumerator Dash(float targetX)
        {
            yield return GetUp();
            targetX = ClampX(targetX);
            if (Math.Abs(targetX - x) < 90 * scale) { yield return MoveTo(targetX, 1); yield break; }
            facing = targetX > x ? 1 : -1;
            yield return Hold(Anim.Dance, 0, 0.14f);
            float x0 = x, dist = targetX - x;
            float dur = Math.Max(0.2f, Math.Abs(dist) / (1900f * scale));
            double t0 = now;
            while (now - t0 < dur)
            {
                float p = (float)((now - t0) / dur);
                p = 1 - (1 - p) * (1 - p);
                x = x0 + dist * p;
                spin = p * 6.2832f * 2;
                Pose(Anim.Dance, 1);
                if ((int)(now * 40) % 3 == 0) Emit(PKind.Spark);
                yield return null;
            }
            x = targetX; spin = 0;
            yield return Hold(Anim.Dance, 2, 0.16f);
            yield return Hold(Anim.Dance, 3, 0.25f);
            Pose(Anim.Idle, 0);
        }

        // jump in an arc; lift = extra height above the higher end point
        IEnumerator Jump(float tx, float ty, float liftBy, IntPtr landOn, Native.RECT landRect)
        {
            yield return GetUp();
            facing = tx >= x ? 1 : -1;
            yield return Hold(Anim.Jump, 2, 0.16f);
            float x0 = x, y0 = y;
            float apex = Math.Min(y0, ty) - liftBy;
            float g = 2200f * scale;
            float up = (float)Math.Sqrt(2 * Math.Max(1, y0 - apex) / g);
            float down = (float)Math.Sqrt(2 * Math.Max(1, ty - apex) / g);
            float total = up + down, t = 0;
            airborne = true;
            perch = IntPtr.Zero;
            while (t < total)
            {
                t = Math.Min(total, t + dt);
                float p = t / total;
                x = x0 + (tx - x0) * p;
                y = apex + 0.5f * g * Sq(t - up);
                Pose(Anim.Jump, t < up ? 0 : 1);
                yield return null;
            }
            x = tx; y = ty;
            perch = landOn; perchRect = landRect;
            airborne = false;
            yield return Hold(Anim.Jump, 2, 0.2f);
            Pose(Anim.Idle, 0);
        }

        // falling (also after being dropped or thrown); thrown or very high falls end dizzy
        IEnumerator Fall(float vx, float vy0, bool thrown)
        {
            airborne = true;
            posture = Posture.Standing;
            perch = IntPtr.Zero;
            float vy = vy0;
            while (true)
            {
                vy = Math.Min(2400f * scale, vy + 2200f * scale * dt);
                y += vy * dt;
                x += vx * dt;
                float lo = area.Left + 60 * scale, hi = area.Right - 60 * scale;
                if (x < lo) { x = lo; vx = -vx * 0.5f; }
                else if (x > hi) { x = hi; vx = -vx * 0.5f; }
                if (y - 160 * scale < area.Top) { y = area.Top + 160 * scale; if (vy < 0) vy = -vy * 0.3f; }
                if (vy > 0 && y >= area.Bottom) break;
                if (Math.Abs(vx) > 60) facing = vx > 0 ? 1 : -1;
                if (thrown) Pose(Anim.Grab, vy < 0 ? 1 : 0); else Pose(Anim.Jump, 1);
                yield return null;
            }
            y = area.Bottom;
            airborne = false;
            if (thrown || vy > 1600f * scale) yield return Dizzy();
            else
            {
                yield return Hold(Anim.Jump, 2, 0.22f);
                Pose(Anim.Idle, 0);
            }
        }

        IEnumerator Dizzy()
        {
            posture = Posture.Sitting;
            Pose(Anim.Sit, 0);
            Say(Pick(new string[] { "Hey!", "Rude.", "Not funny!" }), 2.2f);
            for (int i = 0; i < 2; i++) { Emit(PKind.Question); yield return Hold(Anim.Sit, 0, 0.7f); }
            yield return Hold(Anim.Sit, 1, 0.6f);
            yield return GetUp();
        }

        IEnumerator JumpDown()
        {
            if (perch == IntPtr.Zero) yield break;
            float tx = Math.Max(area.Left + 90 * scale, Math.Min(area.Right - 90 * scale, x + facing * 150 * scale));
            yield return Jump(tx, area.Bottom, 40 * scale, IntPtr.Zero, new Native.RECT());
        }

        // jump up onto the title bar of an open window, look around, come back down
        IEnumerator Explore()
        {
            if (perch != IntPtr.Zero) { yield return JumpDown(); yield break; }
            IntPtr win; Native.RECT r; float landX;
            if (!FindPerch(out win, out r, out landX)) { yield return Wander(0); yield break; }

            float side = landX > x ? -1 : 1;
            yield return MoveTo(landX + side * 140 * scale, 0);
            Native.RECT fresh;
            if (!Native.IsWindowVisible(win) || !Native.FrameRect(win, out fresh) || fresh.Top != r.Top) yield break;
            yield return Jump(landX, r.Top, 70 * scale, win, r);
            if (perch == IntPtr.Zero) yield break;
            yield return Wander(0);
            if (rng.Next(3) == 0) yield return Nap(Range(30, 80));
            else yield return Rest(Range(6, 20));
            yield return JumpDown();
        }

        bool FindPerch(out IntPtr win, out Native.RECT rect, out float landX)
        {
            List<IntPtr> found = new List<IntPtr>();
            List<Native.RECT> rects = new List<Native.RECT>();
            List<float> spots = new List<float>();
            List<Native.RECT> above = new List<Native.RECT>();   // windows higher in z-order
            Rectangle wa = area;
            IntPtr me = Handle;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                Native.RECT r;
                if (h == me || !Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.IsCloaked(h)) return true;
                if (!Native.FrameRect(h, out r)) return true;
                if ((Native.GetWindowLong(h, Native.GWL_EXSTYLE) & Native.WS_EX_TRANSPARENT) != 0) return true;
                bool tall = r.Top - wa.Top > 175 * scale && wa.Bottom - r.Top > 100 * scale;
                if (tall && r.Right - r.Left > 300 && Native.GetWindowTextLength(h) > 0)
                {
                    float lo = Math.Max(r.Left, wa.Left) + 90 * scale;
                    float hi = Math.Min(r.Right, wa.Right) - 90 * scale;
                    if (hi > lo)
                    {
                        float sx = Range(lo, hi);
                        bool covered = false;
                        foreach (Native.RECT a in above)
                            if (sx >= a.Left && sx <= a.Right && r.Top >= a.Top && r.Top <= a.Bottom) covered = true;
                        if (!covered) { found.Add(h); rects.Add(r); spots.Add(sx); }
                    }
                }
                above.Add(r);
                return true;
            }, IntPtr.Zero);

            win = IntPtr.Zero; rect = new Native.RECT(); landX = 0;
            if (found.Count == 0) return false;
            int i = rng.Next(found.Count);
            win = found[i]; rect = rects[i]; landX = spots[i];
            return true;
        }

        IEnumerator Nap(float seconds)
        {
            if (posture != Posture.Lying)
            {
                // usually curl up near an end of the taskbar
                if (perch == IntPtr.Zero && rng.Next(3) > 0)
                    yield return MoveTo(rng.Next(4) == 0 ? area.Left + 140 * scale : area.Right - Range(140, 330) * scale, 0);
                if (posture == Posture.Standing && rng.Next(2) == 0) yield return Yawn();
                yield return SitDown();
                yield return Frames(Anim.Sit, 0.35f, 1, 2);
                posture = Posture.Lying;
            }
            double end = now + seconds, nextZ = now + 1.5;
            while (now < end || Native.IdleSeconds() > 180)
            {
                Pose(Anim.Sit, 3);
                breath = (float)Math.Round((Math.Sin(now * 1.9) + 1) * 1.0);   // 0..2 px
                if (now >= nextZ) { Emit(PKind.Z); nextZ = now + 1.6; }
                yield return null;
            }
            breath = 0;
            yield return GetUp();
        }

        // ------------------------------------------------------------ show-off moves

        IEnumerator Practice()
        {
            yield return GetUp();
            int rounds = rng.Next(2, 4);
            for (int i = 0; i < rounds; i++) yield return Frames(Anim.Dance, 0.17f, 0, 1, 2, 1);
            yield return Hold(Anim.Dance, 3, 0.45f);
            Pose(Anim.Idle, 0);
        }

        // a little dance with music notes
        IEnumerator DanceRoutine()
        {
            yield return GetUp();
            int[] steps = { 3, 0, 3, 2, 1, 2 };
            double t0 = now, end = now + Range(4, 7), nextNote = now;
            while (now < end)
            {
                Pose(Anim.Dance, steps[(int)((now - t0) / 0.24) % steps.Length]);
                lift = Math.Abs((float)Math.Sin((now - t0) * 13)) * 9 * scale;
                if (now >= nextNote) { Emit(PKind.Note); nextNote = now + 0.55; }
                yield return null;
            }
            lift = 0;
            Pose(Anim.Idle, 0);
        }

        // her signature spin
        IEnumerator DeathLotus()
        {
            yield return GetUp();
            yield return Hold(Anim.Dance, 0, 0.3f);
            double t0 = now, nextSpark = now;
            float dur = 1.6f;
            while (now - t0 < dur)
            {
                float p = (float)((now - t0) / dur);
                spin = p * 6.2832f * 5;
                Pose(Anim.Dance, (int)((now - t0) / 0.09) % 2 == 0 ? 1 : 2);
                lift = (float)Math.Sin(p * Math.PI) * 24 * scale;
                if (now >= nextSpark) { Emit(PKind.Spark); nextSpark = now + 0.1; }
                yield return null;
            }
            spin = 0; lift = 0;
            yield return Hold(Anim.Dance, 3, 0.55f);
            Pose(Anim.Idle, 0);
        }

        IEnumerator Hello(string text)
        {
            yield return GetUp();
            Say(text, 2.6f);
            for (int i = 0; i < 5; i++)
            {
                yield return Hold(Anim.Wave, 0, 0.22f);
                yield return Hold(Anim.Wave, 1, 0.16f);
            }
            yield return Hold(Anim.Wave, 1, 0.3f);
            Pose(Anim.Idle, 0);
        }

        IEnumerator Yawn()
        {
            yield return GetUp();
            Say("Yaaawn...", 1.9f);
            yield return Hold(Anim.Wave, 1, 0.25f);
            yield return Hold(Anim.Wave, 2, 1.5f);
            Pose(Anim.Idle, 0);
        }

        // says something, with the mouth moving
        IEnumerator Talk(string text, float seconds)
        {
            yield return GetUp();
            Say(text, seconds);
            double t0 = now, end = now + seconds - 0.4;
            while (now < end)
            {
                Pose(Anim.Wave, (int)((now - t0) / 0.17) % 2 == 0 ? 1 : 3);
                yield return null;
            }
            Pose(Anim.Idle, 0);
        }

        IEnumerator Murmur()
        {
            yield return Talk(Pick(Murmurs), 3.2f);
            yield return Stand(1.5f);
        }

        // variants: 0 love, 1 music, 2 angry, 3 surprised, 4 sparkle, 5 confused, 6 cheer, 7 smirk
        static readonly Anim[] EmoteAnim = { Anim.Wave, Anim.Dance, Anim.Wave, Anim.Grab, Anim.Dance, Anim.Wave, Anim.Dance, Anim.Idle };
        static readonly int[] EmoteFrame = { 1, 2, 3, 1, 0, 3, 3, 1 };

        IEnumerator DoEmote(int v)
        {
            yield return GetUp();
            Pose(EmoteAnim[v], EmoteFrame[v]);
            double start = now, end = now + (v == 6 ? 2.0 : 1.8), next = now;
            while (now < end)
            {
                if (now >= next)
                {
                    switch (v)
                    {
                        case 0: Emit(PKind.Heart); next = now + 0.35; break;
                        case 1: Emit(PKind.Note); next = now + 0.4; break;
                        case 2: if (end - now > 0.2) Emit(PKind.Anger); next = now + 1.0; break;
                        case 3: Emit(PKind.Bang); next = now + 1.2; break;
                        case 4: Emit(PKind.Spark); Emit(PKind.Spark); next = now + 0.5; break;
                        case 5: Emit(PKind.Question); next = now + 1.4; break;
                        case 6: Emit(PKind.Spark); next = now + 0.45; break;
                        default: next = now + 5; break;
                    }
                }
                if (v == 6) lift = Math.Abs((float)Math.Sin((now - start) * 7)) * 30 * scale;
                else if (v == 3) lift = (float)Math.Max(0, 1 - (now - start) / 0.3) * 18 * scale;
                else lift = 0;
                wiggle = v == 2 ? ((int)(now * 30) % 2 == 0 ? 2 : -2) : 0;
                yield return null;
            }
            lift = 0; wiggle = 0;
            Pose(Anim.Idle, 0);
        }

        IEnumerator RandomEmote()
        {
            int[] pool = { 0, 1, 3, 4, 5, 6, 7 };
            return DoEmote(pool[rng.Next(pool.Length)]);
        }

        // poked too often
        IEnumerator Furious()
        {
            Say(Pick(new string[] { "Stop poking me!", "Enough!", "Touch me again..." }), 2.6f);
            yield return DoEmote(2);
            yield return DeathLotus();
            yield return Rest(Range(5, 9));
        }

        IEnumerator WakeGrumpy()
        {
            Say(Pick(new string[] { "Five more minutes...", "Hmph.", "I was sleeping." }), 2.4f);
            yield return GetUp();
            yield return DoEmote(2);
        }

        IEnumerator Chase(float seconds)
        {
            yield return GetUp();
            yield return JumpDown();
            double end = now + seconds;
            while (now < end)
            {
                Point c = Cursor.Position;
                float dx = c.X - x;
                if (Math.Abs(dx) > 110 * scale && Math.Abs(ClampX(c.X) - x) > 20 * scale)
                {
                    if (Math.Abs(dx) > 450 * scale && rng.Next(3) == 0)
                    {
                        yield return Dash(c.X - Math.Sign(dx) * 80 * scale);
                    }
                    else
                    {
                        // run toward the cursor, re-aiming every frame
                        float phase = 0;
                        while (now < end && Math.Abs(Cursor.Position.X - x) > 80 * scale)
                        {
                            float goal = ClampX(Cursor.Position.X);
                            if (Math.Abs(goal - x) < 6 * scale) break;
                            facing = goal > x ? 1 : -1;
                            float step = Math.Min(Math.Abs(goal - x), 320 * scale * dt);
                            x += facing * step;
                            phase += step / (34 * scale);
                            Pose(Anim.Walk, ((int)phase) % 4);
                            lift = (float)Math.Abs(Math.Sin(phase * Math.PI / 2)) * 7 * scale;
                            yield return null;
                        }
                        lift = 0;
                        Pose(Anim.Idle, 0);
                    }
                }
                else
                {
                    facing = dx >= 0 ? 1 : -1;
                    float height = y - c.Y;
                    if (height > 120 * scale && height < 480 * scale)
                    {
                        // crouch, wiggle, then pounce at it
                        double w = now + 0.5;
                        while (now < w) { Pose(Anim.Jump, 2); wiggle = (int)(now * 14) % 2 == 0 ? 2 : -2; yield return null; }
                        wiggle = 0;
                        yield return Jump(ClampX(Cursor.Position.X), area.Bottom,
                            Math.Max(40 * scale, y - Cursor.Position.Y - 60 * scale), IntPtr.Zero, new Native.RECT());
                    }
                    else yield return Frames(Anim.Dance, 0.11f, 0, 1, 2, 1);
                    yield return Hold(Anim.Idle, 0, 0.3f);
                }
                yield return null;
            }
            yield return Rest(Range(3, 7));
        }

        IEnumerator ComeHere()
        {
            yield return GetUp();
            yield return JumpDown();
            yield return Dash(Cursor.Position.X - facing * 90 * scale);
            yield return Hello("Miss me?");
        }

        // ------------------------------------------------------------ clicking and dragging

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { pressed = true; dragging = false; pressAt = Cursor.Position; Capture = true; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressed) return;
            Point c = Cursor.Position;
            if (!dragging && Math.Abs(c.X - pressAt.X) + Math.Abs(c.Y - pressAt.Y) > 8 * dpi)
            {
                dragging = true;
                routines.Clear();
                wiggle = 0; breath = 0; lift = 0; spin = 0;
                perch = IntPtr.Zero; airborne = true; posture = Posture.Standing;
                Say(Pick(new string[] { "Put me down!", "Hey! Hands off!", "Unhand me!" }), 2.2f);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { OpenMenu(); return; }
            if (e.Button != MouseButtons.Left || !pressed) return;
            pressed = false; Capture = false;
            if (dragging)
            {
                dragging = false;
                wiggle = 0;
                area = Screen.FromPoint(Cursor.Position).WorkingArea;
                y = Math.Min(y, area.Bottom);
                float spd = (float)Math.Sqrt(cvx * cvx + cvy * cvy);
                if (spd > 700 * dpi)
                {
                    float vx = Math.Max(-2200f * scale, Math.Min(2200f * scale, cvx * 0.8f));
                    float vy = Math.Max(-2200f * scale, Math.Min(1800f * scale, cvy * 0.8f));
                    Start(Fall(vx, vy, true));
                }
                else Start(Fall(0, 0, false));
            }
            else if (!airborne) React();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && dragging) { dragging = false; pressed = false; Start(Fall(0, 0, false)); }
        }

        void React()
        {
            quickClicks = now - lastClickAt < 0.8 ? quickClicks + 1 : 1;
            lastClickAt = now;

            if (posture == Posture.Lying) { Start(WakeGrumpy()); return; }
            if (quickClicks >= 4) { quickClicks = 0; Start(Furious()); return; }
            int roll = rng.Next(100);
            if (roll < 26) Start(Hello(Pick(Greetings)));
            else if (roll < 48) Start(DoEmote(new int[] { 0, 1, 4, 6, 7 }[rng.Next(5)]));
            else if (roll < 60) Start(Hop());
            else if (roll < 72) Start(Practice());
            else if (roll < 84) Start(DanceRoutine());
            else if (roll < 92) Start(Yawn());
            else Start(Murmur());
        }

        IEnumerator Hop()
        {
            yield return GetUp();
            yield return Jump(x, y, 90 * scale, perch, perchRect);
        }

        // ------------------------------------------------------------ drawing

        // spot above the head where bubbles and icons start (canvas units, before scaling)
        float HeadY()
        {
            return PAD + (posture == Posture.Lying ? 80 : (posture == Posture.Sitting ? 40 : 6));
        }

        void Emit(PKind kind)
        {
            Particle p = new Particle();
            p.Kind = kind;
            p.Seed = (float)rng.NextDouble() * 6.28f;
            float side = Directional(anim) ? facing : 1;
            float hy = HeadY();
            switch (kind)
            {
                case PKind.Heart:
                case PKind.Note:
                    p.X = SIDE + AX + side * Range(46, 70); p.Y = hy + Range(-6, 18); p.Life = 2.0f; break;
                case PKind.Z:
                    p.X = SIDE + AX + facing * Range(24, 42); p.Y = hy - 4; p.Life = 2.6f; break;
                case PKind.Anger:
                    p.X = SIDE + AX + side * 50; p.Y = hy + 2; p.Life = 1.5f; break;
                case PKind.Bang:
                    p.X = SIDE + AX + side * 52; p.Y = hy - 4; p.Life = 1.4f; break;
                case PKind.Question:
                    p.X = SIDE + AX + side * 52; p.Y = hy - 4; p.Life = 1.6f; break;
                default:
                    p.X = SIDE + AX + Range(-70, 70); p.Y = hy + Range(-10, 120); p.Life = 0.9f; break;
            }
            particles.Add(p);
        }

        void UpdateParticles()
        {
            for (int i = particles.Count - 1; i >= 0; i--)
            {
                Particle p = particles[i];
                p.Age += dt;
                switch (p.Kind)
                {
                    case PKind.Heart:
                    case PKind.Note:
                        p.Y -= 28 * dt; p.X += (float)Math.Sin(p.Age * 4 + p.Seed) * 10 * dt; break;
                    case PKind.Z:
                        p.Y -= 20 * dt; p.X += 9 * dt; break;
                }
                if (p.Age > p.Life) particles.RemoveAt(i);
            }
        }

        void Render()
        {
            int left = (int)Math.Round(x + (wiggle - AX - SIDE) * scale);
            int top = (int)Math.Round(y - lift - (BASE + PAD) * scale);
            bool bubbling = bubbleText != null && now <= bubbleUntil;
            string key = left + "," + top + "," + (int)anim + "," + frame + "," + facing + "," + breath + "," + spin + "," + (bubbling ? 1 : 0);
            if (particles.Count == 0 && !bubbling && key == lastRenderKey) return;   // nothing changed: no CPU spent
            lastRenderKey = key;

            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Transparent);
                Bitmap s = sprites[(int)anim][frame];
                int ox = (int)Math.Round(SIDE * scale);
                int feet = (int)Math.Round((BASE + PAD) * scale);
                int h = s.Height + (int)breath;
                int sy = feet - (int)Math.Round(BASE * scale * h / (double)s.Height);

                // a turn around her own axis (Death Lotus / blink dash): squash the width, flip at the back
                float cs = (float)Math.Cos(spin);
                int dw = Math.Max(2, (int)Math.Round(s.Width * Math.Abs(cs)));
                int dx = ox + (s.Width - dw) / 2;
                bool flip = (facing < 0 && Directional(anim)) != (cs < 0);

                bool plain = h == s.Height && dw == s.Width;
                g.InterpolationMode = plain ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                if (flip)
                    g.DrawImage(s, new Point[] { new Point(dx + dw, sy), new Point(dx, sy), new Point(dx + dw, sy + h) });
                else
                    g.DrawImage(s, new Rectangle(dx, sy, dw, h));
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                foreach (Particle p in particles) DrawParticle(g, p);
                if (bubbling) DrawBubble(g);
            }
            Push(left, top);
        }

        static FontFamily family;
        static FontFamily Family
        {
            get
            {
                if (family == null)
                {
                    try { family = new FontFamily("Segoe UI"); }
                    catch (Exception) { family = FontFamily.GenericSansSerif; }
                }
                return family;
            }
        }

        GraphicsPath TextPath(string s, float em, float cx, float cy)
        {
            GraphicsPath path = new GraphicsPath();
            path.AddString(s, Family, (int)FontStyle.Bold, em, new PointF(0, 0), StringFormat.GenericTypographic);
            RectangleF b = path.GetBounds();
            using (Matrix m = new Matrix())
            {
                m.Translate(cx - (b.Left + b.Width / 2f), cy - (b.Top + b.Height / 2f));
                path.Transform(m);
            }
            return path;
        }

        void Ink(Graphics g, GraphicsPath path, Color fill, int alpha)
        {
            using (Pen outline = new Pen(Color.FromArgb(alpha, 45, 25, 60), 3.6f * scale))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(alpha, fill)))
            {
                outline.LineJoin = LineJoin.Round;
                g.DrawPath(outline, path);
                g.FillPath(b, path);
            }
        }

        void DrawParticle(Graphics g, Particle p)
        {
            float t = p.Age / p.Life;
            int alpha = (int)(255 * Math.Max(0f, Math.Min(1f, (1f - t) / 0.35f)));
            if (alpha <= 0) return;
            float px = p.X * scale, py = p.Y * scale, u = 6 * scale;
            using (GraphicsPath path = new GraphicsPath())
            {
                switch (p.Kind)
                {
                    case PKind.Heart:
                        path.AddBezier(px, py + u, px - 2 * u, py - u * 0.3f, px - u * 0.7f, py - u * 1.6f, px, py - u * 0.4f);
                        path.AddBezier(px, py - u * 0.4f, px + u * 0.7f, py - u * 1.6f, px + 2 * u, py - u * 0.3f, px, py + u);
                        Ink(g, path, Color.FromArgb(240, 100, 130), alpha);
                        break;
                    case PKind.Note:
                        path.FillMode = FillMode.Winding;
                        path.AddEllipse(px - u * 0.9f, py + u * 0.3f, u * 1.3f, u * 0.95f);
                        path.AddRectangle(new RectangleF(px + u * 0.2f, py - u * 1.6f, u * 0.35f, u * 1.9f));
                        path.AddBezier(px + u * 0.55f, py - u * 1.6f, px + u * 1.6f, py - u * 1.0f, px + u * 1.5f, py - u * 0.3f, px + u * 0.9f, py - u * 0.1f);
                        path.AddLine(px + u * 0.9f, py - u * 0.1f, px + u * 0.55f, py - u * 0.5f);
                        Ink(g, path, Color.FromArgb(190, 110, 230), alpha);
                        break;
                    case PKind.Z:
                        using (GraphicsPath z = TextPath("Z", (15 + 9 * t) * scale, px, py))
                            Ink(g, z, Color.FromArgb(150, 100, 215), alpha);
                        break;
                    case PKind.Bang:
                        using (GraphicsPath bang = TextPath("!!", 26 * scale * (0.8f + 0.2f * (float)Math.Sin(Math.Min(1f, p.Age * 8) * 1.57f)), px, py))
                            Ink(g, bang, Color.FromArgb(235, 45, 50), alpha);
                        break;
                    case PKind.Question:
                        using (GraphicsPath q = TextPath("?", 30 * scale * (0.8f + 0.2f * (float)Math.Sin(Math.Min(1f, p.Age * 8) * 1.57f)), px, py))
                            Ink(g, q, Color.FromArgb(140, 85, 205), alpha);
                        break;
                    case PKind.Anger:
                    {
                        float pulse = 1f + 0.18f * (float)Math.Sin(p.Age * 16);
                        float r = u * 1.45f * pulse;
                        RectangleF rc = new RectangleF(px - r, py - r, 2 * r, 2 * r);
                        using (Pen dk = new Pen(Color.FromArgb(alpha, 45, 25, 60), 6.4f * scale))
                        using (Pen red = new Pen(Color.FromArgb(alpha, 232, 45, 45), 3.2f * scale))
                        {
                            dk.StartCap = dk.EndCap = LineCap.Round;
                            red.StartCap = red.EndCap = LineCap.Round;
                            for (int i = 0; i < 4; i++) g.DrawArc(dk, rc, 20 + i * 90, 55);
                            for (int i = 0; i < 4; i++) g.DrawArc(red, rc, 20 + i * 90, 55);
                        }
                        break;
                    }
                    default:   // sparkle (icy blue-white, to match her blades)
                    {
                        float r = u * (0.9f + 0.4f * (float)Math.Sin(p.Age * 12 + p.Seed));
                        PointF[] pts = new PointF[8];
                        for (int i = 0; i < 8; i++)
                        {
                            float ang = (float)(i * Math.PI / 4 - Math.PI / 2);
                            float rr = (i % 2 == 0) ? r : r * 0.32f;
                            pts[i] = new PointF(px + (float)Math.Cos(ang) * rr, py + (float)Math.Sin(ang) * rr);
                        }
                        path.AddPolygon(pts);
                        Ink(g, path, Color.FromArgb(150, 225, 255), alpha);
                        break;
                    }
                }
            }
        }

        void DrawBubble(Graphics g)
        {
            double age = now - bubbleStart, left = bubbleUntil - now;
            float fade = (float)Math.Max(0, Math.Min(1, Math.Min(age / 0.12, left / 0.35)));
            if (fade <= 0) return;
            int a = (int)(255 * fade);
            using (Font f = new Font(Family, 13 * scale, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                SizeF ts = g.MeasureString(bubbleText, f, 2000, StringFormat.GenericTypographic);
                float w = Math.Min(canvas.Width - 6, ts.Width + 18 * scale), h = ts.Height + 10 * scale;
                float cx = (SIDE + AX + facing * 6) * scale;
                float l = Math.Max(3, Math.Min(canvas.Width - w - 3, cx - w / 2));
                float tail = 9 * scale;
                float t = Math.Max(2, (HeadY() - 8) * scale - h - tail);
                float rad = 9 * scale;
                using (GraphicsPath p = new GraphicsPath())
                {
                    p.AddArc(l, t, rad * 2, rad * 2, 180, 90);
                    p.AddArc(l + w - rad * 2, t, rad * 2, rad * 2, 270, 90);
                    p.AddArc(l + w - rad * 2, t + h - rad * 2, rad * 2, rad * 2, 0, 90);
                    float tx = Math.Max(l + rad + 6 * scale, Math.Min(l + w - rad - 6 * scale, cx));
                    p.AddLine(tx + 6 * scale, t + h, cx, t + h + tail);
                    p.AddLine(cx, t + h + tail, tx - 6 * scale, t + h);
                    p.AddArc(l, t + h - rad * 2, rad * 2, rad * 2, 90, 90);
                    p.CloseFigure();
                    using (SolidBrush fill = new SolidBrush(Color.FromArgb(a, 255, 255, 255)))
                    using (Pen edge = new Pen(Color.FromArgb(a, 25, 25, 35), 2.2f * scale))
                    {
                        edge.LineJoin = LineJoin.Round;
                        g.FillPath(fill, p);
                        g.DrawPath(edge, p);
                    }
                }
                using (SolidBrush ink = new SolidBrush(Color.FromArgb(a, 25, 25, 35)))
                    g.DrawString(bubbleText, f, ink, l + 9 * scale, t + 5 * scale, StringFormat.GenericTypographic);
            }
        }

        void Push(int left, int top)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr bmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                bmp = canvas.GetHbitmap(Color.FromArgb(0));
                old = Native.SelectObject(mem, bmp);
                Native.SIZE sz = new Native.SIZE(canvas.Width, canvas.Height);
                Native.POINT src = new Native.POINT(0, 0);
                Native.POINT dst = new Native.POINT(left, top);
                Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = 1;
                Native.UpdateLayeredWindow(Handle, screen, ref dst, ref sz, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (bmp != IntPtr.Zero) { Native.SelectObject(mem, old); Native.DeleteObject(bmp); }
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ------------------------------------------------------------ not getting in the way

        bool FullscreenAppActive()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero || h == Handle || h == Native.GetShellWindow()) return false;
            StringBuilder cls = new StringBuilder(64);
            Native.GetClassName(h, cls, cls.Capacity);
            string n = cls.ToString();
            if (n == "WorkerW" || n == "Progman" || n == "Shell_TrayWnd") return false;
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r)) return false;
            Screen s = Screen.FromHandle(h);
            if (s.DeviceName != Screen.FromPoint(new Point((int)x, (int)y - 5)).DeviceName) return false;
            Rectangle b = s.Bounds;
            bool covers = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
            // an ordinary maximized window has a title bar and must not count
            bool captioned = (Native.GetWindowLong(h, Native.GWL_STYLE) & Native.WS_CAPTION) == Native.WS_CAPTION;
            return covers && !captioned;
        }

        void ApplyVisibility()
        {
            bool show = !hiddenByUser && !hiddenByFullscreen;
            Native.ShowWindow(Handle, show ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE);
            lastRenderKey = "";
        }

        void SetHidden(bool value) { hiddenByUser = value; ApplyVisibility(); }

        // ------------------------------------------------------------ menu and settings

        ToolStripMenuItem Item(string text, EventHandler onClick)
        {
            ToolStripMenuItem i = new ToolStripMenuItem(text);
            i.Click += onClick;
            return i;
        }

        ToolStripMenuItem Toggle(string text, bool value, Action<bool> set)
        {
            ToolStripMenuItem i = new ToolStripMenuItem(text);
            i.Checked = value;
            i.CheckOnClick = true;
            i.CheckedChanged += delegate { set(i.Checked); };
            return i;
        }

        void Command(IEnumerator r)
        {
            SetHidden(false);
            if (!airborne && !dragging) Start(r);
        }

        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            menu.Items.Add(Item("Shunpo to my mouse", delegate { Command(ComeHere()); }));
            menu.Items.Add(Item("Chase my mouse", delegate { Command(Chase(15)); }));
            menu.Items.Add(Item("Say hello", delegate { Command(Hello(Pick(Greetings))); }));
            menu.Items.Add(Item("Practice daggers", delegate { Command(Practice()); }));
            menu.Items.Add(Item("Dance", delegate { Command(DanceRoutine()); }));
            menu.Items.Add(Item("Death Lotus", delegate { Command(DeathLotus()); }));
            menu.Items.Add(Item("Yawn", delegate { Command(Yawn()); }));

            ToolStripMenuItem emotes = new ToolStripMenuItem("Emote");
            string[] en = { "Love", "Music", "Angry", "Surprised", "Sparkle", "Confused", "Cheer", "Smirk" };
            for (int i = 0; i < en.Length; i++)
            {
                int v = i;
                emotes.DropDownItems.Add(Item(en[i], delegate { Command(DoEmote(v)); }));
            }
            menu.Items.Add(emotes);
            menu.Items.Add(Item("Climb a window", delegate { Command(Explore()); }));
            menu.Items.Add(Item("Take a nap", delegate { Command(Nap(180)); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Toggle("Chase mouse on its own", chaseEnabled, delegate(bool v) { chaseEnabled = v; SaveSettings(); }));
            menu.Items.Add(Toggle("Climb windows on its own", climbEnabled, delegate(bool v) { climbEnabled = v; SaveSettings(); }));
            menu.Items.Add(Toggle("Do not disturb (clicks pass through)", quiet, delegate(bool v) { SetQuiet(v); }));

            ToolStripMenuItem sizes = new ToolStripMenuItem("Size");
            string[] names = { "Tiny", "Small", "Medium", "Large", "Huge" };
            float[] values = { 0.5f, 0.75f, 1.0f, 1.5f, 2.0f };
            for (int i = 0; i < names.Length; i++)
            {
                float v = values[i];
                sizes.DropDownItems.Add(Item(names[i], delegate { size = v; BuildSprites(); SaveSettings(); }));
            }
            menu.Items.Add(sizes);
            menu.Items.Add(Toggle("Start with Windows", AutoStart(), SetAutoStart));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Item("Hide / show", delegate { SetHidden(!hiddenByUser); }));
            menu.Items.Add(Item("Exit", delegate { Close(); }));
            menu.Opened += delegate { menuOpen = true; };
            menu.Closed += delegate { menuOpen = false; };
        }

        void OpenMenu()
        {
            Native.SetForegroundWindow(Handle);     // lets the menu close when you click elsewhere
            menu.Show(Cursor.Position);
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        bool AutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue("KatarinaDesktopPet") != null;
        }

        void SetAutoStart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("KatarinaDesktopPet", "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue("KatarinaDesktopPet", false);
            }
        }

        string SettingsPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KatarinaDesktopPet.txt"); }
        }

        // "do not disturb" is deliberately not remembered, so she is always clickable after a restart
        void LoadSettings()
        {
            try
            {
                string[] v = File.ReadAllText(SettingsPath).Split(';');
                chaseEnabled = v[0] == "1";
                climbEnabled = v[1] == "1";
                size = Math.Max(0.5f, Math.Min(2.0f, int.Parse(v[2]) / 100f));
            }
            catch (Exception) { }
        }

        void SaveSettings()
        {
            try
            {
                File.WriteAllText(SettingsPath, (chaseEnabled ? "1" : "0") + ";" + (climbEnabled ? "1" : "0")
                    + ";" + (int)Math.Round(size * 100));
            }
            catch (Exception) { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosed(e);
        }
    }

    static class Native
    {
        public const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8,
                         WS_EX_NOACTIVATE = 0x08000000, WS_EX_TRANSPARENT = 0x20;
        public const int GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_CAPTION = 0x00C00000;
        public const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        public struct LASTINPUTINFO { public uint cbSize, dwTime; }

        public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dcDst,
            ref POINT dst, ref SIZE size, IntPtr dcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

        // visible frame of a window (without the invisible resize border)
        public static bool FrameRect(IntPtr h, out RECT r)
        {
            if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0) return true;
            return GetWindowRect(h, out r);
        }

        public static bool IsCloaked(IntPtr h)
        {
            int v;
            return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0;
        }

        public static double IdleSeconds()
        {
            LASTINPUTINFO i = new LASTINPUTINFO();
            i.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref i)) return 0;
            return unchecked((uint)Environment.TickCount - i.dwTime) / 1000.0;
        }
    }
}
