// smena.txt. Recorder.cs — короткие сцены переключателя в кадры PNG для GIF в README
// (ключ --demo --record папка [--scene имя] [--view ВИД]).
// Окна только выдуманные (Demo, как у --demo и --shot): ни одно настоящее окно не перечисляется и не захватывается.
// На экран ничего не выходит: окно переключателя и окно объёмной сцены не показываются, их содержимое рисуется прямо
// в кадр (RenderTargetBitmap), как у --shot и --film. Движение настоящее — те же пружины подсветки и рядов, то же
// появление и тот же уход объёмной сцены (Motion и Place), только время идёт не по часам, а ровными шагами: кадр — через
// 40 мс (25 кадров в секунду), внутри него — мелкие шаги, как кадры монитора. Поэтому запись не зависит от того,
// насколько быстро машина рисует, и не теряет кадров. Хаб, реестр, перехватчик клавиш, настройки и диск (кроме папки
// с кадрами) не трогаются.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DevTxt.Smena
{
    // Сцена: что в кадре, его размер, сколько длится и что происходит со временем (мс от начала)
    class RecScene
    {
        public FrameworkElement Root;
        public double W, H, Scale = 1.5;
        public int Ms;
        public Action<double, double> Tick;   // шаг движения: сейчас (мс) и длина шага (с)
        readonly List<KeyValuePair<double, Action>> events = new List<KeyValuePair<double, Action>>();
        int fired;
        double now;

        // Шаг движения внутри кадра: как кадр монитора на 75 Гц (появление засчитывает кадр не длиннее Flip.MaxDt)
        public const double SubMs = Recorder.FrameMs / 3.0;

        // Разовое событие: нажатие Tab, отпускание Alt. События идут по времени, каждое — один раз.
        public void At(double ms, Action a)
        {
            int i = events.Count;
            while (i > 0 && events[i - 1].Key > ms) i--;
            events.Insert(i, new KeyValuePair<double, Action>(ms, a));
        }

        // Довести сцену до момента t: мелкими шагами, события — в свой шаг
        public void Run(double t)
        {
            Fire(now);
            while (now < t - 1e-9)
            {
                double next = Math.Min(t, now + SubMs);
                Fire(next);
                if (Tick != null) Tick(next, (next - now) / 1000.0);
                now = next;
            }
        }

        void Fire(double t)
        {
            while (fired < events.Count && events[fired].Key <= t + 1e-9) events[fired++].Value();
        }
    }

    // Общий вид выдуманного в семье dev.txt: обои под записью — те же, что у dock.txt
    static class DemoLook
    {
        // Выдуманные обои: тёмная основа, по ней сине-фиолетовый градиент и розоватое свечение снизу справа
        public static Grid Wallpaper()
        {
            var g = new Grid { Background = new SolidColorBrush(Tokens.Dark.Surface), IsHitTestVisible = false };   // audit:ok — выдуманные обои для записи, тёмные при любой теме
            g.Children.Add(new Border { Background = new LinearGradientBrush(Ui.Alpha(Tokens.Palette.Blue, 0.62), Ui.Alpha(Tokens.Palette.Purple, 0.62), 20) });
            var glow = new RadialGradientBrush(Ui.Alpha(Tokens.Palette.Pink, 0.38), Ui.Alpha(Tokens.Palette.Pink, 0)) { Center = new Point(0.82, 1.05), GradientOrigin = new Point(0.82, 1.05), RadiusX = 0.55, RadiusY = 0.9 };
            g.Children.Add(new Border { Background = glow });
            return g;
        }
    }

    static class Recorder
    {
        // hero — сетка из 9 окон; views — объёмные виды подряд; many — 25 окон, ряды прокручиваются
        public static readonly string[] Scenes = { "hero", "views", "many" };
        public const int FrameMs = 40;   // 25 кадров в секунду

        // Объёмные виды сцены views, по порядку (--view ВИД — один этот вид)
        public static readonly string[] Views = { "flip", "cover", "cascade" };

        // Имя сцены из --scene: без него — hero; незнакомое — null
        public static string SceneName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "hero";
            return Array.IndexOf(Scenes, name) >= 0 ? name : null;
        }

        // Записывает сцену в папку: 0001.png, 0002.png… Код выхода 0 — всё записано; 2 — незнакомая сцена; 1 — не вышло.
        // line — одна строка итога.
        public static int Run(string folder, string name, string view, out string line)
        {
            string scene = SceneName(name);
            if (scene == null) { line = "нет такой сцены: " + name + " (есть " + string.Join(", ", Scenes) + ")"; return 2; }
            try
            {
                Directory.CreateDirectory(folder);
                // Прежние кадры этой папки (только 0001.png и т. п.) убираются, чтобы короткая запись не смешалась с длинной
                foreach (string f in Directory.GetFiles(folder, "*.png"))
                    if (Regex.IsMatch(Path.GetFileName(f), @"^\d{4}\.png$")) File.Delete(f);

                RecScene s = Build(scene, view);
                TextElement.SetFontFamily(s.Root, Ui.TextFont);
                TextOptions.SetTextFormattingMode(s.Root, TextFormattingMode.Ideal);

                int pw = (int)Math.Round(s.W * s.Scale), ph = (int)Math.Round(s.H * s.Scale), total = s.Ms / FrameMs;
                var rtb = new RenderTargetBitmap(pw, ph, 96 * s.Scale, 96 * s.Scale, PixelFormats.Pbgra32);
                // Сжатие в PNG — в фоне, в несколько потоков: снимок кадра не ждёт диска
                var queue = new BlockingCollection<KeyValuePair<byte[], int>>(24);
                var workers = new List<Thread>();
                Exception failure = null;
                for (int i = 0; i < Math.Max(2, Math.Min(4, Environment.ProcessorCount - 1)); i++)
                {
                    var th = new Thread(delegate()
                    {
                        foreach (var job in queue.GetConsumingEnumerable())
                        {
                            try
                            {
                                BitmapSource bmp = BitmapSource.Create(pw, ph, 96 * s.Scale, 96 * s.Scale, PixelFormats.Pbgra32, null, job.Key, pw * 4);
                                var enc = new PngBitmapEncoder();
                                enc.Frames.Add(BitmapFrame.Create(bmp));
                                using (var fs = File.Create(Path.Combine(folder, job.Value.ToString("0000") + ".png"))) enc.Save(fs);
                            }
                            catch (Exception e) { failure = e; }
                        }
                    });
                    th.IsBackground = true;
                    th.Start();
                    workers.Add(th);
                }

                try
                {
                    for (int k = 0; k < total; k++)
                    {
                        s.Run(k * FrameMs);
                        s.Root.Measure(new Size(s.W, s.H));
                        s.Root.Arrange(new Rect(0, 0, s.W, s.H));
                        s.Root.UpdateLayout();
                        rtb.Clear();
                        rtb.Render(s.Root);
                        var px = new byte[pw * ph * 4];
                        rtb.CopyPixels(px, pw * 4, 0);
                        queue.Add(new KeyValuePair<byte[], int>(px, k + 1));
                    }
                }
                finally
                {
                    queue.CompleteAdding();
                    foreach (Thread th in workers) th.Join();
                }
                if (failure != null) { line = "запись: " + failure.Message; return 1; }
                line = "запись " + scene + ": кадров " + total + ", " + pw + "x" + ph + ", " + (total * FrameMs) + " мс";
                return 0;
            }
            catch (Exception e)
            {
                line = "запись не вышла: " + e;
                return 1;
            }
        }

        static RecScene Build(string scene, string view)
        {
            if (scene == "views")
            {
                string[] set = view != null && Prefs.Is3D(view) ? new string[] { view } : Views;
                return FlipView.Record(set);
            }
            Switcher.DemoCount = scene == "many" ? 25 : 9;
            return new Switcher(true, false).Record(scene);
        }
    }

    // ───────── Сетка: hero и many ─────────
    partial class Switcher
    {
        const double RecMargin = 28;               // поле кадра вокруг панели
        const double RecScreenW = 1000, RecScreenH = 800;   // «экран», по которому считается раскладка: три колонки

        // Как при Alt+Tab: на выдуманном рабочем столе панель проявляется (Uncloak), выделение шагает (Tab или стрелка
        // вниз), Alt отпущен — панель пропадает сразу, выбранное окно выходит вперёд (Commit)
        internal RecScene Record(string scene)
        {
            bool many = scene == "many";
            items = Demo.Windows(DemoCount);
            sticky = false;
            snap = false;
            firstRow = 0;
            Measure(RecScreenW, RecScreenH);
            Build();
            session.Begin(items.Count, cols, true, false);
            Select(false);
            Content = null;

            var sc = new RecScene { Ms = many ? 4800 : 4400 };
            sc.W = Math.Ceiling(panelW + 2 * RecMargin);
            sc.H = Math.Ceiling(panelH + 2 * RecMargin);
            double ox = -Math.Round((RecScreenW - sc.W) / 2), oy = -Math.Round((RecScreenH - sc.H) / 2);
            var frame = new Canvas { Width = sc.W, Height = sc.H, ClipToBounds = true };
            var before = FlipView.RecDesk(items, RecScreenW, RecScreenH);
            FrameworkElement after = null;
            foreach (FrameworkElement e in new FrameworkElement[] { before, root })
            {
                Canvas.SetLeft(e, ox); Canvas.SetTop(e, oy);
                frame.Children.Add(e);
            }
            root.Visibility = Visibility.Hidden;
            sc.Root = frame;

            const double reveal = 500;
            KeyAction step = many ? KeyAction.Down : KeyAction.Next;
            int steps = many ? 6 : 5;
            double first = reveal + 600, every = many ? 450 : 400;
            double release = first + (steps - 1) * every + 600;
            sc.At(reveal, delegate { root.Visibility = Visibility.Visible; });
            for (int i = 0; i < steps; i++)
                sc.At(first + i * every, delegate
                {
                    // Как Handle: выбор сдвинулся — подсветка и ряды поедут пружиной; кадры здесь шагает запись
                    if (session.Move(step)) { Select(true); StopTicking(); }
                });
            sc.At(release, delegate
            {
                // Alt отпущен: панель пропадает сразу (окно прячется), выбранное окно — поверх остальных
                int chosen = session.Close();
                root.Visibility = Visibility.Hidden;
                var order = new List<WinItem>(items);
                if (chosen >= 0) { WinItem w = order[chosen]; order.RemoveAt(chosen); order.Insert(0, w); }
                after = FlipView.RecDesk(order, RecScreenW, RecScreenH);
                Canvas.SetLeft(after, ox); Canvas.SetTop(after, oy);
                frame.Children.Remove(before);
                frame.Children.Insert(0, after);
            });
            sc.Tick = delegate(double now, double dt)
            {
                // Появление — как в Uncloak: только прозрачность, за Tokens.Motion.FastMs
                double u = (now - reveal) / Tokens.Motion.FastMs;
                panelHost.Opacity = u <= 0 ? 0 : u >= 1 ? 1 : Ui.EaseOut.Ease(u);
                if (hx != tx || hy != ty || sy != tsy) Glide(dt);
            };
            return sc;
        }
    }

    // ───────── Объёмные виды: views ─────────
    partial class FlipView
    {
        const double RecW = 1040, RecH = 600;   // «экран» объёмной сцены — он же кадр

        // Выдуманный рабочий стол w×h: обои семьи (DemoLook) и окна на своих местах (как у --film), первое в списке — сверху.
        // Место окна — по его номеру в Demo (Hwnd), а не по месту в списке: окно, вышедшее вперёд, остаётся на своём месте.
        internal static FrameworkElement RecDesk(List<WinItem> order, double w, double h)
        {
            var desk = new Grid { Width = w, Height = h, ClipToBounds = true };
            desk.Children.Add(DemoLook.Wallpaper());
            var windows = new Canvas();
            for (int i = order.Count - 1; i >= 0; i--)
            {
                WinItem it = order[i];
                if (it.Minimized) continue;
                Win.RECT r = RecSpot(it, w, h);
                FrameworkElement el = Demo.Window(it, r.Right - r.Left, r.Bottom - r.Top);
                el.Width = r.Right - r.Left; el.Height = r.Bottom - r.Top;
                Canvas.SetLeft(el, r.Left); Canvas.SetTop(el, r.Top);
                windows.Children.Add(el);
            }
            desk.Children.Add(windows);
            return desk;
        }

        static Win.RECT RecSpot(WinItem it, double w, double h) { return FilmSpot(it, it.Hwnd.ToInt32() - 1000, w, h); }

        static BitmapSource RecImage(FrameworkElement el, double width, double height, double k)
        {
            el.Measure(new Size(width, height));
            el.Arrange(new Rect(0, 0, width, height));
            el.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(width * k), (int)Math.Ceiling(height * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
            bmp.Render(el);
            bmp.Freeze();
            return bmp;
        }

        // Один показ на виде v, как у --film: окна летят со своих мест, фон перетекает из рабочего стола в размытые обои
        void RecOpen(string v, List<WinItem> items, BitmapSource desk, BitmapSource wall, double k)
        {
            view = v;
            mon = new Win.RECT { Right = (int)RecW, Bottom = (int)RecH };
            scale = 1;
            w = RecW; h = RecH;
            sticky = false;
            snap = false;
            StayCloaked = true;
            Fit(w, h);
            hint.Visibility = Visibility.Collapsed;
            phase = Phase.Shown;
            leaving = false; leaveTo = -1;

            monImage = desk; monW = desk.PixelWidth; monH = desk.PixelHeight;
            MonitorGot = true;
            brushA.ImageSource = desk;
            layerA.Visibility = Visibility.Visible;
            brushB.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
            brushB.Viewbox = new Rect(0, 0, 1, 1);
            brushB.ImageSource = wall;
            layerB.Visibility = Visibility.Visible;
            deskShown = true;

            Build(items, true);
            foreach (FlipCard c in cards)
            {
                if (c.Item.Minimized) continue;
                Win.RECT r = RecSpot(c.Item, w, h);
                // Окно на своём месте: «живая картинка» — то же окно, нарисованное в его размер
                c.HasHome = true;
                c.Rect = r;
                c.Home = Flip.Home(r.Left, r.Top, r.Right, r.Bottom, 0, 0, 1, w, h);
                c.Aspect = (r.Right - r.Left) / (double)(r.Bottom - r.Top);
                Flip.Front(view, c.Aspect, w, h, out c.FrontW, out c.FrontH);
                FrameworkElement el = Demo.Window(c.Item, r.Right - r.Left, r.Bottom - r.Top);
                el.Width = r.Right - r.Left; el.Height = r.Bottom - r.Top;
                Paint(c, RecImage(el, r.Right - r.Left, r.Bottom - r.Top, k));
                c.ShowsLive = true;
                c.Cropped = false;
            }
            LiftHomes();
            int n = cards.Count;
            selected = Logic.StartIndex(n, true, false);
            pos = Flip.StartPos(selected, n);
            target = Flip.Nearest(pos, selected, n); vel = 0;
            posFrom = pos;
            gliding = pos != target;
            Caption();
            awaiting = true;
            appearing = true;
            elapsed = 0;
            openEnd = Flip.OpenMs;
            typical = RecScene.SubMs / 1000;
            Content = null;
            Place();
            Uncloak();
        }

        // Шаг движения: тот же Motion и Place, что в кадре; уход доигран — сцена убирается (Hide)
        void RecTick(double local, double dt)
        {
            if (phase == Phase.Idle) return;
            typical = Pace.Typical(typical, dt);
            Motion(dt, local, dt * 1000);
            Place();
            if (LeaveOver()) Hide();
        }

        // Сцена views: на каждом виде — появление, пара шагов (Tab), отпускание Alt: выбранное окно летит на своё место
        // и выходит вперёд; следующий показ начинается с этого рабочего стола
        internal static RecScene Record(string[] views)
        {
            var sc = new RecScene { W = RecW, H = RecH };
            double k = sc.Scale;
            var frame = new Grid { Width = RecW, Height = RecH, ClipToBounds = true };
            var deskView = new Image { Stretch = Stretch.Fill };
            var host = new Grid();
            frame.Children.Add(deskView);
            frame.Children.Add(host);
            sc.Root = frame;
            BitmapSource wall = RecImage(DemoLook.Wallpaper(), RecW, RecH, k);

            List<WinItem> order = Demo.Windows(9);
            deskView.Source = RecImage(RecDesk(order, RecW, RecH), RecW, RecH, k);
            FlipView flip = null;
            double segStart = 0;
            BitmapSource afterDesk = null;
            const double lead = 200, firstStep = 560, every = 320, settle = 560;
            double t = lead;
            foreach (string v in views)
            {
                // План показа: сколько шагов (два; если второй пришёлся на свёрнутое окно — три: свёрнутому лететь некуда)
                List<WinItem> items = new List<WinItem>(order);
                int n = items.Count, sel = Logic.StartIndex(n, true, false), steps = 2;
                if (items[(sel + steps) % n].Minimized) steps++;
                int chosen = (sel + steps) % n;
                var next = new List<WinItem>(items);
                WinItem pick = next[chosen];
                next.RemoveAt(chosen);
                next.Insert(0, pick);
                BitmapSource before = RecImage(RecDesk(items, RecW, RecH), RecW, RecH, k);
                BitmapSource after = RecImage(RecDesk(next, RecW, RecH), RecW, RecH, k);
                double start = t;
                string view = v;
                sc.At(start, delegate
                {
                    flip = new FlipView();
                    flip.RecOpen(view, items, before, wall, k);
                    segStart = start;
                    afterDesk = after;
                    host.Children.Clear();
                    host.Children.Add(flip.root);
                    deskView.Source = before;
                });
                for (int i = 0; i < steps; i++)
                    sc.At(start + firstStep + i * every, delegate { flip.Select(Logic.Move(flip.selected, flip.cards.Count, 1), true); });
                double commit = start + firstStep + steps * every;
                sc.At(commit, delegate { flip.Close(flip.cards[flip.selected].Item, null); });
                t = commit + settle;
                order = next;
            }
            sc.Ms = (int)(Math.Ceiling((t - settle + Flip.LeaveMs + 250) / Recorder.FrameMs) * Recorder.FrameMs);
            sc.Tick = delegate(double now, double dt)
            {
                if (flip == null) return;
                flip.RecTick(now - segStart, dt);
                if (flip.phase != Phase.Idle) return;
                // Уход доигран: дальше — рабочий стол, на котором выбранное окно уже впереди
                host.Children.Clear();
                deskView.Source = afterDesk;
                flip = null;
            };
            return sc;
        }
    }
}
