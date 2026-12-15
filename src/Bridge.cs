// smena.txt. Bridge.cs — приёмник для мода Windhawk (mods/devtxt-smena-alt-tab.wh.cpp). Мод сидит в Explorer и ловит
// системное сочетание Alt+Tab (WM_HOTKEY) — то самое, что Windows отдаёт Explorer, когда наш перехватчик клавиатуры
// нажатия не проглотил: впереди окно с правами администратора, Windows молча сняла перехватчик или перехватчик
// нарочно пропустил Tab, потому что мод на месте (Logic.PassToMod). Мод пересылает сочетание сюда, и показ идёт
// тем же путём, что у перехватчика (KeyMachine.FromBridge).
//
// Договор с модом (менять только вместе с ним):
//   окно верхнего уровня класса ClassName, скрытое, никогда не показывается (его находит FindWindow);
//   сообщение RegisterWindowMessage(MessageName); wParam — модификаторы MOD_* (Alt 1, Ctrl 2, Shift 4),
//   lParam — версия договора (Logic.BridgeVersion; от прежнего мода — Logic.BridgeVersionPost, другую не принимаем);
//   версия 2: мод шлёт SendMessageTimeout, ждёт ответа не дольше 100 мс и гасит системный Alt+Tab, только если ответ 1 —
//   нажатие мы взяли (Receive). Отказ, нет ответа, окно зависло — открывается системный переключатель. Поэтому окно
//   живёт в своём потоке (Own): поток окна переключателя бывает занят сотни мс или висит (StallGuard). В старшем слове
//   wParam — младшие 16 бит GetTickCount() в момент отправки (Stamp): сообщение старше StaleMs мод уже не ждёт;
//   версия 1: PostMessage, ответа мод не ждёт и системный Alt+Tab гасит сразу;
//   окна нет — мод оставляет родной Alt+Tab. Поэтому окно есть, только пока мы готовы (Logic.BridgeOn);
//   пока перехват в Explorer стоит, мод держит именованный объект ModName — так мы знаем, что мод на месте.
// Без мода и без Windhawk всё работает как раньше, через перехватчик.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace DevTxt.Smena
{
    static class Bridge
    {
        public const string ClassName = "DevTxt.Smena.Bridge";
        public const string ProbeClassName = "DevTxt.Smena.Bridge.Probe";   // --bridgeprobe: настоящий мод это окно не найдёт
        public const string MessageName = "devtxt.smena.alttab";
        public const string ModName = @"Local\DevTxt.Smena.AltTab.Mod";
        public const int ModPollMs = 3000;      // как часто смотрим, на месте ли мод (в пуле потоков, не в перехватчике)
        public const int TrustTickMs = 50;      // как часто проверяется срок ModTrust.WaitMs, пока ждём сообщения моста
        // Сообщение версии 2 старше этого мод, вероятно, уже не ждёт (Stale). Мод ждёт 100 мс, а GetTickCount идёт шагами
        // около 16 мс: принятое сообщение моложе 96 мс, и ответ успевает
        public const int StaleMs = 80;
        public const int AltTickMs = 50;        // как часто поток окна смотрит, отпущен ли Alt, пока Alt+Tab — системного (Yield)
        public const int RefusedMs = 1000;      // столько после отказа «опоздали» системный переключатель на экране — из-за него

        delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public int Size, Style;
            public WndProc Proc;
            public int ClassExtra, WindowExtra;
            public IntPtr Instance, Icon, Cursor, Background;
            public string Menu, Name;
            public IntPtr SmallIcon;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenMutex(uint access, bool inherit, string name);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("user32.dll")] static extern bool ReplyMessage(IntPtr result);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int size, out int length);

        const uint WS_POPUP = 0x80000000, MSGFLT_ALLOW = 1, SYNCHRONIZE = 0x00100000;
        const int ERROR_CLASS_ALREADY_EXISTS = 1410;

        static readonly WndProc proc = Proc;   // ссылка хранится, чтобы сборщик мусора не убрал её из-под Windows
        static readonly Action<KeyAction, int> post = Post;
        static volatile IntPtr hwnd;
        static uint message;
        static string registered;
        static KeyMachine machine;
        static Dispatcher ui;
        static Dispatcher own;                 // поток окна-приёмника (Own)
        static Action<KeyAction, int> act;
        static DispatcherTimer trustTimer, altTimer;
        static double altUpSince = -1;         // с какого момента опрос видит Alt отпущенным (altTimer)
        static Timer modTimer;
        static bool announced;
        static volatile bool refused;

        // false — окна-приёмника нет никогда: --demo, --shot, --selftest, --headless, --no-hook и пробы, кроме --bridgeprobe
        public static bool Allowed;
        public static string Class = ClassName;
        // Мод на месте (объект ModName открывается). Читается в потоке перехватчика — только готовое значение
        public static volatile bool ModPresent;
        public static Func<bool> ModProbe = ModOpens;
        public static int Received, Ignored, Echoes, Lost, Late;   // для пробы и журнала
        // Когда приёмник в последний раз отказал моду, опоздав (Environment.TickCount): системный переключатель тогда
        // открыл мод — перехватчик Windows не снимала
        public static volatile int RefusedAt;
        // Зажат ли Alt — для опроса, пока Alt+Tab системного (Yield). В --bridgeprobe подменяется
        public static Func<bool> AltDown = delegate { return Win.KeyDown(KeyMachine.Alt); };

        // Окно-приёмник есть
        public static bool Up { get { return hwnd != IntPtr.Zero; } }

        // Отказ «опоздали» был только что (за RefusedMs до now, Environment.TickCount)
        public static bool RefusedLately(int now)
        {
            int age = unchecked(now - RefusedAt);
            return refused && age >= 0 && age < RefusedMs;
        }

        // Отметка времени в сообщении версии 2: младшие 16 бит часов (GetTickCount, Environment.TickCount — одни и те же)
        // в старшем слове wParam. Модификаторы — в младшем, BridgeParse смотрит только их биты
        public static long Stamp(int ticks) { return (long)(ticks & 0xFFFF) << 16; }

        // Сколько мс сообщению к моменту now (Environment.TickCount). Счёт по модулю 65536 — переход через ноль не мешает
        public static int Age(long w, int now) { return unchecked((now - (int)((w >> 16) & 0xFFFF)) & 0xFFFF); }

        // Сообщение версии 2 опоздало: мод его уже, вероятно, не ждёт. У версии 1 отметки нет — не проверяется
        public static bool Stale(long w, long l, int now) { return l == Logic.BridgeVersion && Age(w, now) > StaleMs; }

        // act — что делать с действием KeyMachine, пришедшим от моста (в обычном запуске — Switcher.FromBridge)
        public static void Setup(KeyMachine m, Dispatcher dispatcher, Action<KeyAction, int> handler)
        {
            machine = m; ui = dispatcher; act = handler;
        }

        // Действия перехватчика: Defer — Tab пропущен в расчёте на мод (ждём его сообщения), остальное — переключателю
        public static Action<KeyAction, int> Keys(Switcher switcher)
        {
            return delegate(KeyAction a, int g) { if (a == KeyAction.Defer) Deferred(); else switcher.Handle(a, g); };
        }

        // Смотреть, на месте ли мод: сразу и раз в ModPollMs, в пуле потоков
        public static void Start()
        {
            if (!Allowed || modTimer != null) return;
            modTimer = new Timer(delegate { bool on; try { on = ModProbe(); } catch { on = false; } ModPresent = on; }, null, 0, ModPollMs);
        }

        // Выход программы: окна нет, опроса нет, потока окна-приёмника нет. В потоке окна.
        public static void Stop()
        {
            if (modTimer != null) { modTimer.Dispose(); modTimer = null; }
            try { if (trustTimer != null) trustTimer.Stop(); } catch { }
            try { if (altTimer != null) altTimer.Stop(); } catch { }
            Dispatcher d = own;
            own = null;
            if (d != null)
            {
                try { d.Invoke(new Action(Destroy)); } catch { }
                try { d.BeginInvokeShutdown(DispatcherPriority.Normal); } catch { }
            }
            ModPresent = false;
        }

        // Окно есть, только пока smena.txt готова принять Alt+Tab. В потоке окна; зовётся при смене настроек и «в стороне».
        // Создаётся и убирается окно в своём потоке (Own); к возврату отсюда это уже сделано
        public static void Sync()
        {
            bool on = Allowed && Logic.BridgeOn(Prefs.Replace, Prefs.Paused, Aside.On);
            Dispatcher d = on ? Own() : own;
            if (d == null) return;
            try { d.Invoke(new Action(delegate { if (on) Create(); else Destroy(); })); } catch { }
        }

        // Сторож потока окна сработал (StallGuard.Step): окна-приёмника нет, пока поток окна не очнётся (Switcher.Recover
        // зовёт Sync). Мод любой версии окна не найдёт и оставит системный Alt+Tab. Мод версии 1 гасит его, не дожидаясь
        // ответа, а окно-приёмник в своём потоке вместе с потоком окна не виснет — иначе каждое нажатие терялось бы до
        // самого выхода программы (StallWatch.KillMs). Из любого потока, без ожиданий; Send — по порядку с Invoke из Sync
        public static void Suspend()
        {
            Dispatcher d = own;
            if (d == null) return;
            try { d.BeginInvoke(DispatcherPriority.Send, new Action(Destroy)); } catch { }
        }

        // Поток окна-приёмника. Свой, а не поток окна переключателя: мод ждёт ответа не дольше 100 мс, а поток окна
        // бывает занят сотни мс или висит (StallGuard). Здесь только окно-приёмник и решение KeyMachine; действия уходят
        // потоку окна так же, как у перехватчика.
        static Dispatcher Own()
        {
            if (own != null) return own;
            // Код ответа компилируется заранее: первое нажатие не ждёт компилятора
            try
            {
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(typeof(Bridge).GetMethod("Receive").MethodHandle);
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(typeof(Bridge).GetMethod("Stale").MethodHandle);
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(typeof(KeyMachine).GetMethod("FromBridge").MethodHandle);
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(typeof(Bridge).GetMethod("Post", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).MethodHandle);
            }
            catch { }
            Dispatcher d = null;
            var ready = new ManualResetEvent(false);
            var t = new Thread(delegate()
            {
                d = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            }) { IsBackground = true, Name = "smena bridge", Priority = ThreadPriority.Highest };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.WaitOne(2000);
            own = d;
            return d;
        }

        // Сама smena.txt запущена с повышенными правами
        public static bool SelfElevated()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out token)) return false;   // TOKEN_QUERY
            try { int value, length; return GetTokenInformation(token, 20, out value, 4, out length) && value != 0; }   // TokenElevation
            finally { CloseHandle(token); }
        }

        static bool ModOpens()
        {
            IntPtr h = OpenMutex(SYNCHRONIZE, false, ModName);
            if (h == IntPtr.Zero) return false;
            CloseHandle(h);
            return true;
        }

        static void Create()
        {
            if (hwnd != IntPtr.Zero) return;
            if (message == 0) message = RegisterWindowMessage(MessageName);
            if (message == 0) return;
            IntPtr inst = GetModuleHandle(null);
            if (registered != Class)
            {
                var wc = new WNDCLASSEX { Size = Marshal.SizeOf(typeof(WNDCLASSEX)), Proc = proc, Instance = inst, Name = Class };
                if (RegisterClassEx(ref wc) == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS) return;
                registered = Class;
            }
            // Окно верхнего уровня (не «только для сообщений»): его должен находить FindWindow. Размер 0, никогда не показывается
            IntPtr h = CreateWindowEx((uint)(Logic.WS_EX_TOOLWINDOW | Logic.WS_EX_NOACTIVATE), Class, Program.Id + ".txt", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            if (h == IntPtr.Zero) return;
            // smena.txt запущена с повышенными правами — сообщение от Explorer всё равно доходит. Без них фильтр не трогаем:
            // Explorer и так на нашем уровне, а открытый фильтр пропускал бы сообщение и от процессов с низким уровнем доверия
            if (SelfElevated()) ChangeWindowMessageFilterEx(h, message, MSGFLT_ALLOW, IntPtr.Zero);
            hwnd = h;
        }

        static void Destroy()
        {
            IntPtr h = hwnd;
            if (h == IntPtr.Zero) return;
            hwnd = IntPtr.Zero;
            DestroyWindow(h);
        }

        static IntPtr Proc(IntPtr h, uint msg, IntPtr w, IntPtr l)
        {
            if (msg != 0 && msg == message)
            {
                // Исключение не должно уйти в Windows: показ сбрасывает сам Switcher (Abort), здесь — только не упасть.
                // Ответ 1 — нажатие наше, 0 — мод оставляет системный Alt+Tab
                bool taken = false;
                try { taken = Receive(w.ToInt64(), l.ToInt64()); } catch { }
                return taken ? new IntPtr(1) : IntPtr.Zero;
            }
            return DefWindowProc(h, msg, w, l);
        }

        // Сообщение моста, в потоке окна-приёмника (проверки зовут напрямую). true — нажатие наше: мод гасит системный
        // переключатель; false — открывается системный. Мод ждёт ответа не дольше 100 мс, поэтому ответ уходит сразу,
        // как решено (ReplyMessage): раньше него — только действие для потока окна (BeginInvoke, без ожидания), всё
        // остальное — после. Сообщение мода версии 1 никто не ждёт: ответ ничего не значит.
        public static bool Receive(long w, long l)
        {
            bool shift, other;
            if (!Logic.BridgeParse(w, l, out shift, out other)) { ReplyMessage(IntPtr.Zero); Ignored++; return false; }
            Received++;
            KeyMachine m = machine;
            if (m == null) { ReplyMessage(IntPtr.Zero); return false; }
            m.Trust.Arrived();
            // Поток приёмника добрался до сообщения поздно (сборка мусора, подкачка памяти после простоя, нагрузка): мод,
            // вероятно, уже не ждёт и открыл системный переключатель — наш открылся бы поверх. Ответ 0, ничего не делаем,
            // и до отпускания Alt переключение ведёт системный (Yield): следующий Tab тоже идёт ему, а не открывает наш
            if (Stale(w, l, Environment.TickCount))
            {
                m.Yield();
                ReplyMessage(IntPtr.Zero);
                RefusedAt = Environment.TickCount;
                refused = true;
                Late++;
                WatchAlt();
                return false;
            }
            KeyAction a;
            int g;
            // Действие уходит потоку окна ещё под замком KeyMachine (Post): действия моста и перехватчика встают в очередь
            // окна в том порядке, в каком KeyMachine их решила
            bool fresh = m.FromBridge(shift, other, out a, out g, post);
            // Эхо — Tab, который перехватчик уже обработал сам: нажатие наше, системный переключатель не нужен
            bool taken = !fresh || a != KeyAction.None;
            ReplyMessage(taken ? new IntPtr(1) : IntPtr.Zero);
            Announce();
            if (!fresh) { Echoes++; return true; }
            Dispatcher d = ui;
            if (taken)
            {
                if (act == null) return true;
                // Как у перехватчика: и сторожу (Hook.Posting — StallGuard.Arm), вне замка KeyMachine. Поток окна завис —
                // сторож пропускает клавиши мимо нас (Pass), следующее нажатие получает ответ 0, а это действие, очнувшись,
                // поток отбросит
                Action p = Hook.Posting;
                if (p != null) p();
                return true;
            }
            // Отказ: впереди окно на весь экран (LeaveAlone) или поток окна завис (Pass) — мод версии 2 открывает системный
            // переключатель. Окно стало на весь экран, не сменив переднего (F11, видео, игра из окна): в сторону сразу, не
            // дожидаясь опроса. Тогда окна-приёмника нет, и мод версии 1, который гасит системный Alt+Tab не дожидаясь
            // ответа, теряет не больше одного нажатия
            if (d != null && !m.Passing && !m.Active) d.BeginInvoke(new Action(delegate { Aside.Foreground(Front()); }));
            return false;
        }

        // Действие KeyMachine — потоку окна, без ожидания (без потока окна, в проверках, — сразу). Зовётся под замком
        // KeyMachine (FromBridge)
        static void Post(KeyAction a, int g)
        {
            Action<KeyAction, int> h = act;
            if (h == null) return;
            Dispatcher d = ui;
            if (d != null) d.BeginInvoke(DispatcherPriority.Send, h, a, g); else h(a, g);
        }

        // Первое сообщение моста за запуск — строка в журнал. Пишет её поток окна (журнал пишет он), в простое: ни ответ
        // моду, ни действие для переключателя её не ждут
        static void Announce()
        {
            if (announced) return;
            announced = true;
            const string line = "Alt+Tab пришёл через мод Windhawk (devtxt-smena-alt-tab): системное сочетание переслано из Explorer. Дальше за запуск эта строка не повторяется";
            Dispatcher d = ui;
            if (d == null) { Journal.Write(line); return; }
            try { d.BeginInvoke(DispatcherPriority.Background, new Action(delegate { Journal.Write(line); })); } catch { }
        }

        // Системный переключатель открыт при зажатом Alt: до отпускания Alt Alt+Tab — его (KeyMachine.Yield). Из любого
        // потока
        public static void Yield()
        {
            KeyMachine m = machine;
            if (m == null) return;
            m.Yield();
            WatchAlt();
        }

        // Пока Alt+Tab — системного (Yield), поток окна раз в AltTickMs смотрит, отпущен ли Alt. Отпускание обычно видит
        // перехватчик, но не тогда, когда впереди окно администратора или перехватчик снят. Отпущен — только если опрос
        // видит это AltPoll.GraceMs подряд: пока впереди окно администратора, опрос может показывать Alt отпущенным,
        // хотя его держат, а системный переключатель, выйдя вперёд, это исправляет
        static void WatchAlt()
        {
            Dispatcher d = ui;
            if (d == null || machine == null) return;
            if (!d.CheckAccess()) { try { d.BeginInvoke(new Action(WatchAlt)); } catch { } return; }
            if (altTimer == null)
            {
                altTimer = new DispatcherTimer(DispatcherPriority.Normal, d) { Interval = TimeSpan.FromMilliseconds(AltTickMs) };
                altTimer.Tick += delegate
                {
                    KeyMachine km = machine;
                    bool held = true;
                    try { held = AltDown(); } catch { }
                    if (km == null || !km.Yielded) { altTimer.Stop(); return; }
                    if (held) { altUpSince = -1; return; }
                    double now = KeyMachine.Ms;
                    if (altUpSince < 0) altUpSince = now;
                    if (now - altUpSince < AltPoll.GraceMs) return;
                    km.AltUp();
                    altTimer.Stop();
                };
            }
            altUpSince = -1;
            altTimer.Start();
        }

        // Перехватчик пропустил открывающий Tab в расчёте на мод: следим за сроком ModTrust.WaitMs
        public static void Deferred()
        {
            if (machine == null || ui == null) return;
            if (trustTimer == null)
            {
                trustTimer = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromMilliseconds(TrustTickMs) };
                trustTimer.Tick += delegate
                {
                    if (machine.Trust.Check(machine.Now()))
                    {
                        Lost++;
                        Journal.Write("мод Windhawk объявил о себе, но Alt+Tab не переслал — smena.txt снова ловит сама");
                    }
                    if (!machine.Trust.Pending) trustTimer.Stop();
                };
            }
            trustTimer.Start();
        }

        // Какое окно впереди
        public static IntPtr Front() { return GetForegroundWindow(); }

        // Вывести своё окно вперёд: мод разрешил это (AllowSetForegroundWindow), пока Explorer держит передний план.
        // true — оно впереди
        public static bool TakeFront(IntPtr h)
        {
            return h != IntPtr.Zero && SetForegroundWindow(h) && GetForegroundWindow() == h;
        }
    }

    // --bridgeprobe: проверка приёмника без экрана, без настоящего перехватчика и без мода. Окно-приёмник — с пробным
    // именем класса (Bridge.ProbeClassName: настоящий мод его не найдёт); сообщения шлёт другой поток — FindWindow и
    // PostMessage, как мод версии 1, или SendMessageTimeout с ответом, как мод версии 2. «Перехватчик» — заглушка:
    // нажатия подаются в тот же KeyMachine.Key, действия уходят в поток окна так же, как у Hook. Переключатель — без
    // экрана, окна выдуманные. «Мод на месте» подменяется.
    // Настройки на диск не пишутся, реестр и сеть не трогаются. Одна строка итога; код выхода 0 — всё так.
    static class BridgeProbe
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);

        const uint SMTO_BLOCK = 0x1, SMTO_ABORTIFHUNG = 0x2;

        static int failed, checks;
        static readonly StringBuilder notes = new StringBuilder();
        static void Check(bool ok, string what) { checks++; if (!ok) { failed++; notes.Append(" | НЕТ: ").Append(what); } }

        public static int Run(out string line)
        {
            Prefs.Persist = false;
            Prefs.Reset();
            Bridge.Class = Bridge.ProbeClassName;
            Bridge.Allowed = true;
            Bridge.ModPresent = false;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Dispatcher ui = app.Dispatcher;
            var switcher = new Switcher(true, true);   // выдуманные окна, без экрана
            switcher.Prepare();
            var machine = new KeyMachine();
            switcher.Machine = machine;
            machine.ModPresent = delegate { return Bridge.ModPresent; };
            machine.BridgeUp = delegate { return Bridge.Up; };
            var log = new List<KeyAction>();   // что получил переключатель (в потоке окна)
            Action<KeyAction, int> keys = Bridge.Keys(switcher);
            Action<KeyAction, int> fromHook = delegate(KeyAction a, int g) { if (a != KeyAction.Defer) log.Add(a); keys(a, g); };
            Bridge.Setup(machine, ui, delegate(KeyAction a, int g) { log.Add(a); switcher.FromBridge(a, g); });
            Action sync = delegate { Bridge.Sync(); };
            Prefs.Changed += sync;
            uint msg = RegisterWindowMessage(Bridge.MessageName);
            string result = "";

            var script = new Thread(delegate()
            {
                Action<Action> onUi = delegate(Action a) { ui.Invoke(a); };
                Func<string> seen = delegate { string s = ""; onUi(delegate { s = string.Join(",", log.ConvertAll(delegate(KeyAction a) { return a.ToString(); }).ToArray()); log.Clear(); }); return s; };
                // Ждём, пока поток окна разберёт всё, что ему послали (сообщения и действия заглушки)
                Action settle = delegate { Thread.Sleep(60); onUi(delegate { }); ui.Invoke(new Action(delegate { }), DispatcherPriority.ApplicationIdle); };
                Func<IntPtr> find = delegate { return FindWindow(Bridge.ProbeClassName, null); };
                Func<int, int, bool> post = delegate(int w, int l) { IntPtr h = find(); return h != IntPtr.Zero && PostMessage(h, msg, new IntPtr(w), new IntPtr(l)); };
                // Как мод версии 2: в старшем слове wParam — отметка времени (ago — на столько мс раньше, чем сейчас), ждём
                // ответа не дольше 100 мс. -1 — ответа нет
                Func<int, int, int> sendAgo = delegate(int w, int ago)
                {
                    IntPtr h = find(), r;
                    long stamped = (uint)w | Bridge.Stamp(unchecked(Environment.TickCount - ago));
                    if (h == IntPtr.Zero || SendMessageTimeout(h, msg, new IntPtr(stamped), new IntPtr(Logic.BridgeVersion), SMTO_BLOCK | SMTO_ABORTIFHUNG, 100, out r) == IntPtr.Zero) return -1;
                    return r.ToInt32();
                };
                Func<int, int> send = delegate(int w) { return sendAgo(w, 0); };
                // Заглушка перехватчика: тот же KeyMachine.Key, действие — в поток окна без ожидания и под замком KeyMachine,
                // как в Hook.Callback
                bool alt = false, shift = false;
                Action<KeyAction, int> toUi = delegate(KeyAction a, int g) { ui.BeginInvoke(DispatcherPriority.Send, fromHook, a, g); };
                Func<int, bool, bool> key = delegate(int vk, bool down)
                {
                    if (vk == KeyMachine.Alt) alt = down;
                    KeyAction a;
                    int g;
                    bool eat = machine.Key(vk, vk == KeyMachine.Tab ? KeyMachine.TabScan : 0, down, alt, shift, false, out a, out g, toUi);
                    if (vk == KeyMachine.Shift) shift = down;
                    return eat;
                };
                // Опрос «Alt зажат?» (пока Alt+Tab — системного) смотрит на ту же заглушку, а не на настоящую клавиатуру
                Bridge.AltDown = delegate { return alt; };
                try
                {
                    onUi(delegate { sync(); });
                    Check(find() != IntPtr.Zero, "окно-приёмник с пробным именем находится FindWindow");
                    Check(msg != 0, "сообщение моста зарегистрировано");

                    // ── Без мода: перехватчик не видит Alt+Tab, всё приходит сообщениями моста ──
                    post(Logic.ModAlt, 1); settle();
                    string s1 = seen();
                    Check(s1 == "Open" && machine.Active, "Alt+Tab от моста открывает показ (" + s1 + ")");
                    post(Logic.ModAlt, 1); settle();
                    string s2 = seen();
                    Check(s2 == "Next", "ещё раз — шаг вперёд (" + s2 + ")");
                    post(Logic.ModAlt | Logic.ModShift, 1); settle();
                    string s3 = seen();
                    Check(s3 == "Prev", "Alt+Shift+Tab — шаг назад (" + s3 + ")");
                    int ignored = Bridge.Ignored;
                    post(Logic.ModAlt, 3); post(Logic.ModShift, 1); post(Logic.ModAlt | Logic.ModWin, 1); settle();
                    string s4 = seen();
                    Check(s4 == "" && Bridge.Ignored == ignored + 3, "чужая версия договора, без Alt и с Win — не принимаются (" + s4 + ")");
                    // Перехватчик сам обработал Tab при зажатом Alt — сообщение моста сразу за ним — то же нажатие
                    key(KeyMachine.Alt, true);
                    bool ate = key(KeyMachine.Tab, true);
                    int echoes = Bridge.Echoes;
                    post(Logic.ModAlt, 1); settle();
                    string s5 = seen();
                    Check(ate && s5 == "Next" && Bridge.Echoes == echoes + 1, "сообщение сразу после Tab, обработанного перехватчиком, отсекается (" + s5 + ")");
                    key(KeyMachine.Tab, false);
                    Thread.Sleep((int)Logic.BridgeEchoMs + 50);
                    post(Logic.ModAlt, 1); settle();
                    string s6 = seen();
                    Check(s6 == "Next", "через " + Logic.BridgeEchoMs + " мс сообщение — снова шаг (" + s6 + ")");
                    key(KeyMachine.Alt, false); settle();
                    string s7 = seen();
                    Check(s7 == "Commit" && !machine.Active, "Alt отпущен — выбор (" + s7 + ")");
                    // Ctrl+Alt+Tab, пока показа нет, не наш — как у перехватчика
                    post(Logic.ModAlt | Logic.ModControl, 1); settle();
                    string s8 = seen();
                    Check(s8 == "" && !machine.Active, "Ctrl+Alt+Tab от моста показ не открывает (" + s8 + ")");

                    // ── Пауза: окна нет; продолжить — снова есть ──
                    onUi(delegate { Prefs.SetPaused(true); });
                    Check(find() == IntPtr.Zero, "приостановлено — окна-приёмника нет");
                    onUi(delegate { Prefs.SetPaused(false); });
                    Check(find() != IntPtr.Zero, "продолжить — окно-приёмник снова есть");
                    onUi(delegate { Prefs.Set("replace", false); });
                    Check(find() == IntPtr.Zero, "замена Alt+Tab выключена — окна нет");
                    onUi(delegate { Prefs.Set("replace", true); });
                    Check(find() != IntPtr.Zero, "замена включена — окно есть");

                    // ── Договор 2: мод ждёт ответа. 1 — нажатие наше, 0 — мод оставляет системный Alt+Tab ──
                    int ans1 = send(Logic.ModAlt); settle();
                    string got1 = seen();
                    Check(ans1 == 1 && got1 == "Open" && machine.Active, "Alt+Tab с ожиданием ответа — ответ 1 и показ (" + ans1 + ", " + got1 + ")");
                    key(KeyMachine.Alt, true); key(KeyMachine.Alt, false); settle(); seen();
                    int ans2 = send(Logic.ModAlt | Logic.ModControl); settle();
                    string got2 = seen();
                    Check(ans2 == 0 && got2 == "" && !machine.Active, "отказ (Ctrl+Alt+Tab) — ответ 0: откроется системный переключатель (" + ans2 + ")");
                    machine.Pass();
                    int ans3 = send(Logic.ModAlt); settle();
                    string got3 = seen();
                    machine.Resume();
                    Check(ans3 == 0 && got3 == "", "поток окна завис (Pass) — ответ 0, действия нет (" + ans3 + ")");
                    // Поток приёмника добрался до сообщения поздно — мод уже не ждёт: ответ 0, показа нет
                    key(KeyMachine.Alt, true);
                    int late = Bridge.Late;
                    int ans5 = sendAgo(Logic.ModAlt, 500); settle();
                    string got5 = seen();
                    Check(ans5 == 0 && got5 == "" && !machine.Active && Bridge.Late == late + 1, "сообщение старше " + Bridge.StaleMs + " мс — ответ 0, показа нет (" + ans5 + ", " + got5 + ")");
                    // Системный переключатель открыт, Alt ещё зажат: следующий Alt+Tab — его, и от моста, и у перехватчика
                    int ans6 = send(Logic.ModAlt);
                    bool tabPassed = !key(KeyMachine.Tab, true);
                    key(KeyMachine.Tab, false); settle();
                    string got6 = seen();
                    Check(ans6 == 0 && tabPassed && got6 == "" && !machine.Active, "после опоздавшего, пока Alt зажат, Alt+Tab ведёт системный переключатель: ответ 0, Tab мимо (" + ans6 + ", " + got6 + ")");
                    key(KeyMachine.Alt, false); settle(); seen();
                    Check(!machine.Yielded, "Alt отпущен — Alt+Tab снова наш");
                    // Отпускание Alt прошло мимо перехватчика (впереди окно администратора): его замечает опрос клавиш
                    key(KeyMachine.Alt, true);
                    int ans7 = sendAgo(Logic.ModAlt, 500); settle();
                    bool yielded = machine.Yielded;
                    alt = false;   // Alt отпущен, а перехватчик этого не видел
                    Thread.Sleep((int)AltPoll.GraceMs + 4 * Bridge.AltTickMs); settle();
                    Check(ans7 == 0 && yielded && !machine.Yielded, "отпускание Alt, которого перехватчик не видел, замечает опрос клавиш");
                    seen();
                    // Поток окна занят — ответ моду от этого не зависит: окно-приёмник в своём потоке
                    var busy = new ManualResetEvent(false);
                    ui.BeginInvoke(new Action(delegate { busy.Set(); Thread.Sleep(400); }));
                    busy.WaitOne(2000);
                    var took = Stopwatch.StartNew();
                    int ans4 = send(Logic.ModAlt);
                    long tookMs = took.ElapsedMilliseconds;
                    settle();
                    string got4 = seen();
                    Check(ans4 == 1 && tookMs < 100 && got4 == "Open", "поток окна занят — ответ всё равно сразу (" + tookMs + " мс), показ — когда поток освободится (" + got4 + ")");
                    key(KeyMachine.Alt, true); key(KeyMachine.Alt, false); settle(); seen();

                    // ── Поток окна завис, сторож сработал: окна-приёмника нет — мод любой версии оставляет системный Alt+Tab ──
                    var guard = new StallGuard(ui, false) { Machine = machine, Busy = delegate { return false; } };
                    // Как Switcher.Recover: показ сброшен, клавиши снова наши, окно-приёмник — снова
                    guard.Recovered = delegate(double ms) { machine.End(); machine.Resume(); Bridge.Sync(); };
                    guard.Arm();
                    bool ask;
                    double silent;
                    guard.Step(0, out ask, out silent);
                    bool tripped = guard.Step(StallWatch.TripMs, out ask, out silent) == StallStep.Trip;
                    settle();
                    Check(tripped && machine.Passing && find() == IntPtr.Zero && !Bridge.Up, "сторож сработал — окна-приёмника нет: мод версии 1 не гасит системный Alt+Tab");
                    onUi(delegate { guard.Answer(); });
                    Check(!machine.Passing && find() != IntPtr.Zero && Bridge.Up, "поток окна очнулся — окно-приёмник снова есть");
                    guard.Stop();

                    // ── Мод на месте: перехватчик пропускает открывающий Tab, показ открывает сообщение моста ──
                    Bridge.ModPresent = true;
                    key(KeyMachine.Alt, true);
                    bool eaten = key(KeyMachine.Tab, true);
                    Check(!eaten && !machine.Active, "мод на месте — открывающий Tab пропущен дальше");
                    post(Logic.ModAlt, 1); settle();
                    string m1 = seen();
                    Check(m1 == "Open" && machine.Active && machine.Trust.Trusted && !machine.Trust.Pending, "показ открыт сообщением моста (" + m1 + ")");
                    key(KeyMachine.Tab, false);
                    bool stepEaten = key(KeyMachine.Tab, true); key(KeyMachine.Tab, false); settle();
                    string m2 = seen();
                    Check(stepEaten && m2 == "Next", "шаг во время показа ведёт перехватчик и глотает Tab (" + m2 + ")");
                    key(KeyMachine.Alt, false); settle();
                    string m3 = seen();
                    Check(m3 == "Commit", "Alt отпущен — выбор (" + m3 + ")");
                    // Alt+` мод не получает — перехватчик открывает сам
                    key(KeyMachine.Alt, true);
                    KeyAction ga; int gg;
                    bool graveEaten = machine.Key(0xC0, KeyMachine.GraveScan, true, true, false, false, out ga, out gg);
                    Check(graveEaten && ga == KeyAction.OpenSame, "Alt+` при моде на месте перехватчик открывает сам");
                    machine.End();
                    key(KeyMachine.Alt, false);
                    settle(); seen();

                    // ── Мод объявил о себе, но сообщение не пришло: доверие снято, следующий Tab глотается ──
                    key(KeyMachine.Alt, true);
                    bool passed = !key(KeyMachine.Tab, true);
                    key(KeyMachine.Tab, false);
                    Thread.Sleep((int)ModTrust.WaitMs + 4 * Bridge.TrustTickMs);
                    settle();
                    Check(passed && !machine.Trust.Trusted && Bridge.Lost == 1, "сообщения нет за " + ModTrust.WaitMs + " мс — мод считается неработающим");
                    seen();
                    bool selfEaten = key(KeyMachine.Tab, true); key(KeyMachine.Tab, false); settle();
                    string d1 = seen();
                    Check(selfEaten && d1 == "Open" && machine.Active, "следующий Alt+Tab перехватчик глотает и открывает сам (" + d1 + ")");
                    key(KeyMachine.Alt, false); settle(); seen();

                    // ── Сообщение моста пришло — доверие вернулось ──
                    post(Logic.ModAlt, 1); settle();
                    string r1 = seen();
                    Check(r1 == "Open" && machine.Trust.Trusted, "сообщение моста — доверие вернулось (" + r1 + ")");
                    machine.End();
                    key(KeyMachine.Alt, true);
                    bool again = !key(KeyMachine.Tab, true);
                    key(KeyMachine.Tab, false);
                    Check(again, "после возврата доверия открывающий Tab снова идёт к моду");
                    post(Logic.ModAlt, 1); settle();
                    string r2 = seen();
                    Check(r2 == "Open", "и показ открывает сообщение моста (" + r2 + ")");
                    key(KeyMachine.Alt, false); settle(); seen();

                    result = "сообщений моста принято " + Bridge.Received + ", не по договору " + Bridge.Ignored + ", эхо " + Bridge.Echoes + ", опоздавших " + Bridge.Late + "; доверие к моду снималось " + Bridge.Lost + " раз";
                }
                catch (Exception e) { failed++; notes.Append(" | ошибка: ").Append(e.GetType().Name).Append(": ").Append(e.Message); }
                finally
                {
                    try { onUi(delegate { Bridge.Stop(); }); } catch { }
                    Check(find() == IntPtr.Zero, "на выходе окна-приёмника нет");
                    ui.BeginInvokeShutdown(DispatcherPriority.Normal);
                }
            }) { IsBackground = true, Name = "smena bridge probe" };
            script.Start();
            app.Run();
            script.Join(5000);
            line = (failed == 0 ? "bridgeprobe: ok, " : "bridgeprobe: нет, ") + checks + " проверок; " + result + notes.ToString();
            return failed == 0 ? 0 : 1;
        }
    }
}
