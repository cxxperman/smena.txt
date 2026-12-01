// smena.txt. Bridge.cs — приёмник для мода Windhawk (mods/devtxt-smena-alt-tab.wh.cpp). Мод сидит в Explorer и ловит
// системное сочетание Alt+Tab (WM_HOTKEY) — то самое, что Windows отдаёт Explorer, когда наш перехватчик клавиатуры
// нажатия не проглотил: впереди окно с правами администратора, Windows молча сняла перехватчик или перехватчик
// нарочно пропустил Tab, потому что мод на месте (Logic.PassToMod). Мод пересылает сочетание сюда, и показ идёт
// тем же путём, что у перехватчика (KeyMachine.FromBridge).
//
// Договор с модом (менять только вместе с ним):
//   окно верхнего уровня класса ClassName, скрытое, никогда не показывается (его находит FindWindow);
//   сообщение RegisterWindowMessage(MessageName); wParam — модификаторы MOD_* (Alt 1, Ctrl 2, Shift 4),
//   lParam — версия договора (Logic.BridgeVersion, другую не принимаем);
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

        const uint WS_POPUP = 0x80000000, MSGFLT_ALLOW = 1, SYNCHRONIZE = 0x00100000;
        const int ERROR_CLASS_ALREADY_EXISTS = 1410;

        static readonly WndProc proc = Proc;   // ссылка хранится, чтобы сборщик мусора не убрал её из-под Windows
        static volatile IntPtr hwnd;
        static uint message;
        static string registered;
        static KeyMachine machine;
        static Dispatcher ui;
        static Action<KeyAction, int> act;
        static DispatcherTimer trustTimer;
        static Timer modTimer;
        static bool announced;

        // false — окна-приёмника нет никогда: --demo, --shot, --selftest, --headless, --no-hook и пробы, кроме --bridgeprobe
        public static bool Allowed;
        public static string Class = ClassName;
        // Мод на месте (объект ModName открывается). Читается в потоке перехватчика — только готовое значение
        public static volatile bool ModPresent;
        public static Func<bool> ModProbe = ModOpens;
        public static int Received, Ignored, Echoes, Lost;   // для пробы и журнала

        // Окно-приёмник есть
        public static bool Up { get { return hwnd != IntPtr.Zero; } }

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

        // Выход программы: окна нет, опроса нет. В потоке окна.
        public static void Stop()
        {
            if (modTimer != null) { modTimer.Dispose(); modTimer = null; }
            try { if (trustTimer != null) trustTimer.Stop(); } catch { }
            Destroy();
            ModPresent = false;
        }

        // Окно есть, только пока smena.txt готова принять Alt+Tab. В потоке окна; зовётся при смене настроек и «в стороне».
        public static void Sync()
        {
            if (Allowed && Logic.BridgeOn(Prefs.Replace, Prefs.Paused, Aside.On)) Create(); else Destroy();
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
            // smena.txt запущена с повышенными правами — сообщение от Explorer всё равно доходит
            ChangeWindowMessageFilterEx(h, message, MSGFLT_ALLOW, IntPtr.Zero);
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
                // Исключение не должно уйти в Windows: показ сбрасывает сам Switcher (Abort), здесь — только не упасть
                try { Receive(w.ToInt64(), l.ToInt64()); } catch { }
                return IntPtr.Zero;
            }
            return DefWindowProc(h, msg, w, l);
        }

        // Сообщение моста, в потоке окна
        static void Receive(long w, long l)
        {
            bool shift, other;
            if (!Logic.BridgeParse(w, l, out shift, out other)) { Ignored++; return; }
            Received++;
            if (machine == null) return;
            machine.Trust.Arrived();
            if (!announced)
            {
                announced = true;
                Journal.Write("Alt+Tab пришёл через мод Windhawk (devtxt-smena-alt-tab): системное сочетание переслано из Explorer. Дальше за запуск эта строка не повторяется");
            }
            KeyAction a;
            int g;
            if (!machine.FromBridge(shift, other, out a, out g)) { Echoes++; return; }
            // Отказ (LeaveAlone и т. п.) — нажатие теряется: мод уже погасил системный переключатель. Поэтому окно-приёмник
            // исчезает заранее, когда мы не готовы (Sync)
            if (a != KeyAction.None && act != null) act(a, g);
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
    // PostMessage, как мод. «Перехватчик» — заглушка: нажатия подаются в тот же KeyMachine.Key, действия уходят в поток
    // окна так же, как у Hook. Переключатель — без экрана, окна выдуманные. «Мод на месте» подменяется.
    // Настройки на диск не пишутся, реестр и сеть не трогаются. Одна строка итога; код выхода 0 — всё так.
    static class BridgeProbe
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);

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
                // Заглушка перехватчика: тот же KeyMachine.Key, действие — в поток окна без ожидания, как в Hook.Callback
                bool alt = false, shift = false;
                Func<int, bool, bool> key = delegate(int vk, bool down)
                {
                    if (vk == KeyMachine.Alt) alt = down;
                    KeyAction a;
                    int g;
                    bool eat = machine.Key(vk, vk == KeyMachine.Tab ? KeyMachine.TabScan : 0, down, alt, shift, false, out a, out g);
                    if (vk == KeyMachine.Shift) shift = down;
                    if (a != KeyAction.None) ui.BeginInvoke(DispatcherPriority.Send, fromHook, a, g);
                    return eat;
                };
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
                    post(Logic.ModAlt, 2); post(Logic.ModShift, 1); post(Logic.ModAlt | Logic.ModWin, 1); settle();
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

                    result = "сообщений моста принято " + Bridge.Received + ", не по договору " + Bridge.Ignored + ", эхо " + Bridge.Echoes + "; доверие к моду снималось " + Bridge.Lost + " раз";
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
