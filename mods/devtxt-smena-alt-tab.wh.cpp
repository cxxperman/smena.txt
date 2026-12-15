// ==WindhawkMod==
// @id              devtxt-smena-alt-tab
// @name            smena.txt Alt+Tab
// @description     Hands Alt+Tab to the smena.txt switcher, even when its keyboard hook can't see the key
// @description:ru-RU Передаёт Alt+Tab переключателю smena.txt, даже когда его перехватчик клавиш нажатия не видит
// @version         2.0.0
// @author          dev.txt
// @include         explorer.exe
// ==/WindhawkMod==

// ==WindhawkModReadme==
/*
# smena.txt Alt+Tab

Мод для переключателя окон smena.txt (семья dev.txt™). Настроек нет: мод
включают и выключают целиком.

smena.txt ловит Alt+Tab своим перехватчиком клавиатуры. Иногда он нажатия не
видит: впереди окно, запущенное от имени администратора, или Windows молча
сняла перехватчик. Тогда Alt+Tab получает Explorer и открывает системный
переключатель. Этот мод сидит в Explorer, ловит там же системное сочетание
Alt+Tab (и Alt+Shift+Tab) и пересылает его smena.txt.

- smena.txt запущена и взяла нажатие — она открывает свой переключатель,
  системный не появляется.
- smena.txt не запущена, приостановлена, замена Alt+Tab выключена, она
  «в стороне» на время игры или не ответила за 100 мс — мод ничего не меняет,
  открывается системный переключатель.
- Ctrl+Alt+Tab и сочетания с Win мод не трогает.

Договор с smena.txt: окно класса `DevTxt.Smena.Bridge`, сообщение
`RegisterWindowMessage("devtxt.smena.alttab")`, wParam — модификаторы
(MOD_ALT, MOD_SHIFT) в младшем слове и младшие 16 бит `GetTickCount()` в
момент отправки в старшем, lParam — версия договора (2). Мод посылает
сообщение и ждёт ответа не дольше 100 мс: ответ 1 — smena.txt взяла нажатие,
системный переключатель не открывается; иначе открывается системный.
Сообщение, до которого smena.txt добралась позже 80 мс, она не берёт: мод
к тому времени, вероятно, уже открыл системный переключатель. smena.txt, которая
знает только договор 1, отвечает 0: первое нажатие откроет системный
переключатель, дальше Alt+Tab ловит её перехватчик, как без мода. Пока
перехват в Explorer стоит, мод держит объект `Local\DevTxt.Smena.AltTab.Mod` —
по нему smena.txt узнаёт, что мод на месте.
*/
// ==/WindhawkModReadme==

// Мод нарочно маленький: ошибка в нём роняет Explorer. Только экспортируемые функции Windows, без символов и без
// перехвата функций Explorer. Перехват — WH_GETMESSAGE на одном потоке Explorer: на том, что получает WM_HOTKEY
// системного Alt+Tab.

#include <windows.h>
#include <tlhelp32.h>

#include <atomic>

namespace {

// Договор с smena.txt (src/Bridge.cs). Менять только вместе с ней.
constexpr PCWSTR kBridgeClass = L"DevTxt.Smena.Bridge";
constexpr PCWSTR kBridgeMessage = L"devtxt.smena.alttab";
constexpr PCWSTR kPresenceName = L"Local\\DevTxt.Smena.AltTab.Mod";
constexpr LPARAM kContractVersion = 2;
// Сколько ждём ответа smena.txt. Её окно-приёмник живёт в своём потоке и отвечает за доли мс
constexpr UINT kReplyMs = 100;

// Поток Explorer, которому приходит WM_HOTKEY системного Alt+Tab: поток окна
// ApplicationManager_ImmersiveShellWindow, он же поток с описанием «Immersive Shell».
constexpr PCWSTR kShellWindowClass = L"ApplicationManager_ImmersiveShellWindow";
constexpr PCWSTR kShellThreadName = L"Immersive Shell";

constexpr DWORD kTaskbarWaitMs = 1000;    // как часто ждём панель задач, пока Explorer запускается
constexpr DWORD kFindFirstMs = 2000;      // первая пауза между поисками потока
constexpr DWORD kFindMaxMs = 60000;       // дольше паузы не растут
constexpr UINT kLeaveHookMs = 1000;       // снятие перехвата: сколько ждём, пока поток Explorer вернётся в GetMessage
constexpr DWORD kLeaveHookSpareMs = 50;   // окна у потока нет или он не отвечает: столько ждём вслепую

UINT g_message;                 // зарегистрированное сообщение; получается один раз при загрузке
HHOOK g_hook;                   // только в рабочем потоке мода
HANDLE g_hookThread;            // поток Explorer с перехватом: по нему узнаём, что он завершился
DWORD g_hookTid;                // его номер
HANDLE g_presence;              // «мод на месте» для smena.txt; есть, только пока стоит перехват
std::atomic<int> g_calls;       // сколько вызовов перехвата сейчас идёт: выгружаться можно только при нуле
HANDLE g_stop;
HANDLE g_worker;

// Вызывается в потоке Explorer на каждое сообщение. Не выделяет память и не пишет в журнал; ждёт только ответа
// smena.txt на Alt+Tab, не дольше kReplyMs.
LRESULT CALLBACK GetMessageProc(int code, WPARAM wParam, LPARAM lParam) {
    g_calls++;
    if (code == HC_ACTION && wParam == PM_REMOVE) {
        MSG* msg = reinterpret_cast<MSG*>(lParam);
        if (msg->message == WM_HOTKEY && HIWORD(msg->lParam) == VK_TAB) {
            const UINT mods = LOWORD(msg->lParam);
            // Alt+Tab и Alt+Shift+Tab. Ctrl+Alt+Tab и сочетания с Win остаются системными: smena.txt их тоже не берёт
            if ((mods & MOD_ALT) && !(mods & (MOD_WIN | MOD_CONTROL))) {
                // Окна нет — smena.txt не запущена или сейчас не готова: родной Alt+Tab
                HWND bridge = FindWindowW(kBridgeClass, nullptr);
                // Окно есть, но его поток не разбирает сообщения (smena.txt зависла) — тоже родной Alt+Tab, сразу
                if (bridge && !IsHungAppWindow(bridge)) {
                    // Explorer только что получил сочетание и может отдать передний план дальше
                    DWORD pid = 0;
                    GetWindowThreadProcessId(bridge, &pid);
                    if (pid) {
                        AllowSetForegroundWindow(pid);
                    }
                    // Explorer получает пустое сообщение вместо сочетания, только если smena.txt ответила 1 — взяла
                    // нажатие. Отказ (впереди игра, поток окна smena.txt завис), нет ответа за kReplyMs, ошибка — родной
                    // Alt+Tab.
                    // SMTO_BLOCK: пока ждём, этот поток не разбирает посланные ему сообщения — ни код Explorer, ни
                    // проверка при снятии перехвата (LeaveHook) не попадают внутрь этого вызова
                    // В старшем слове wParam — младшие 16 бит GetTickCount() перед отправкой: по ним smena.txt видит, что
                    // добралась до сообщения, когда мы уже не ждём, и не открывает свой переключатель поверх системного
                    const WPARAM stamp = static_cast<WPARAM>(GetTickCount() & 0xFFFF) << 16;
                    DWORD_PTR taken = 0;
                    if (SendMessageTimeoutW(bridge, g_message, static_cast<WPARAM>(mods) | stamp, kContractVersion,
                                            SMTO_BLOCK | SMTO_ABORTIFHUNG, kReplyMs, &taken) &&
                        taken == 1) {
                        msg->message = WM_NULL;
                    }
                }
            }
        }
    }
    const LRESULT result = CallNextHookEx(nullptr, code, wParam, lParam);
    g_calls--;
    return result;
}

// Поток Explorer с сочетанием Alt+Tab; 0 — сейчас его нет
DWORD FindShellThread() {
    const DWORD self = GetCurrentProcessId();
    if (HWND window = FindWindowW(kShellWindowClass, nullptr)) {
        DWORD pid = 0;
        const DWORD tid = GetWindowThreadProcessId(window, &pid);
        if (tid && pid == self) {
            return tid;
        }
    }

    // Запасной путь: поток с описанием «Immersive Shell»
    DWORD found = 0;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snapshot == INVALID_HANDLE_VALUE) {
        return 0;
    }
    THREADENTRY32 entry{};
    entry.dwSize = sizeof(entry);
    for (BOOL more = Thread32First(snapshot, &entry); more && !found;
         more = Thread32Next(snapshot, &entry)) {
        if (entry.th32OwnerProcessID != self) {
            continue;
        }
        HANDLE thread = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, entry.th32ThreadID);
        if (!thread) {
            continue;
        }
        PWSTR name = nullptr;
        if (SUCCEEDED(GetThreadDescription(thread, &name)) && name &&
            wcscmp(name, kShellThreadName) == 0) {
            found = entry.th32ThreadID;
        }
        if (name) {
            LocalFree(name);
        }
        CloseHandle(thread);
    }
    CloseHandle(snapshot);
    return found;
}

// Ставит перехват на поток, если он есть. true — стоит.
bool HookShellThread() {
    const DWORD tid = FindShellThread();
    if (!tid) {
        return false;
    }
    HANDLE thread = OpenThread(SYNCHRONIZE, FALSE, tid);
    if (!thread) {
        return false;
    }
    // Поток своего же процесса: модуль не нужен
    HHOOK hook = SetWindowsHookExW(WH_GETMESSAGE, GetMessageProc, nullptr, tid);
    if (!hook) {
        Wh_Log(L"SetWindowsHookEx(WH_GETMESSAGE) failed: %u", GetLastError());
        CloseHandle(thread);
        return false;
    }
    g_hook = hook;
    g_hookThread = thread;
    g_hookTid = tid;
    // Перехват стоит — объявляем о себе
    g_presence = CreateMutexW(nullptr, FALSE, kPresenceName);
    Wh_Log(L"Hooked explorer thread %u", tid);
    return true;
}

// Первое окно потока (EnumThreadWindows)
BOOL CALLBACK FirstWindow(HWND hwnd, LPARAM param) {
    *reinterpret_cast<HWND*>(param) = hwnd;
    return FALSE;
}

// Ждёт, пока поток tid вернётся из перехвата в GetMessage/PeekMessage. g_calls == 0 ещё не значит, что поток вне
// модуля: он мог уже войти в GetMessageProc, но не дойти до g_calls++, или уже уменьшить счётчик, но не вернуться.
// Посланное сообщение поток разбирает только в GetMessage/PeekMessage (внутри перехвата — нет: там SMTO_BLOCK),
// поэтому, когда WM_NULL разобран, прежний вызов перехвата закончен.
void LeaveHook(DWORD tid) {
    if (!tid || tid == GetCurrentThreadId()) {
        return;
    }
    HWND window = FindWindowW(kShellWindowClass, nullptr);
    DWORD pid = 0;
    if (!window || GetWindowThreadProcessId(window, &pid) != tid || pid != GetCurrentProcessId()) {
        window = nullptr;
        EnumThreadWindows(tid, FirstWindow, reinterpret_cast<LPARAM>(&window));
    }
    if (!window || !SendMessageTimeoutW(window, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, kLeaveHookMs, nullptr)) {
        // Окна у потока нет или он не отвечает: хотя бы даём ему закончить вызов
        Sleep(kLeaveHookSpareMs);
    }
}

void UnhookShellThread() {
    // Сначала перестаём объявлять о себе: smena.txt снова ловит Alt+Tab сама
    if (g_presence) {
        CloseHandle(g_presence);
        g_presence = nullptr;
    }
    const HHOOK hook = g_hook;
    const HANDLE thread = g_hookThread;
    const DWORD tid = g_hookTid;
    g_hook = nullptr;
    g_hookThread = nullptr;
    g_hookTid = 0;
    if (hook) {
        UnhookWindowsHookEx(hook);
    }
    // Вызовы, уже идущие в потоке Explorer, должны выйти из модуля до выгрузки. Новые после снятия перехвата не
    // начинаются, поэтому ожидание всегда кончается.
    while (g_calls > 0) {
        Sleep(1);
    }
    // Поток жив — ждём, пока он вернётся в GetMessage (LeaveHook); завершился — в модуле его нет. Потом счётчик ещё
    // раз: WM_NULL мог разобрать чужой перехват, которого мы зовём через CallNextHookEx, — поток тогда ещё в нашем
    if (hook && thread && WaitForSingleObject(thread, 0) == WAIT_TIMEOUT) {
        LeaveHook(tid);
        while (g_calls > 0) {
            Sleep(1);
        }
    }
    if (thread) {
        CloseHandle(thread);
    }
}

DWORD WINAPI WorkerProc(LPVOID) {
    // Сочетание получает только Explorer с панелью задач. Окна папок в отдельном процессе Explorer тут ни при чём.
    for (;;) {
        if (HWND taskbar = FindWindowW(L"Shell_TrayWnd", nullptr)) {
            DWORD pid = 0;
            GetWindowThreadProcessId(taskbar, &pid);
            if (pid != GetCurrentProcessId()) {
                return 0;
            }
            break;
        }
        // Explorer ещё запускается
        if (WaitForSingleObject(g_stop, kTaskbarWaitMs) != WAIT_TIMEOUT) {
            return 0;
        }
    }

    // Ставит перехват и ставит заново, если поток создан заново. Пока потока нет — ищет его всё реже.
    DWORD interval = kFindFirstMs;
    for (;;) {
        if (!g_hook) {
            HookShellThread();
        }
        const HANDLE events[] = {g_stop, g_hookThread};
        const DWORD result =
            WaitForMultipleObjects(g_hook ? 2 : 1, events, FALSE, g_hook ? INFINITE : interval);
        if (result == WAIT_TIMEOUT) {
            interval = interval * 2 < kFindMaxMs ? interval * 2 : kFindMaxMs;
        } else if (result == WAIT_OBJECT_0 + 1) {
            // Поток завершился (его номер может достаться другому): снимаем и ищем заново
            UnhookShellThread();
            interval = kFindFirstMs;
        } else {
            break;
        }
    }

    UnhookShellThread();
    return 0;
}

}  // namespace

BOOL Wh_ModInit() {
    g_message = RegisterWindowMessageW(kBridgeMessage);
    if (!g_message) {
        return FALSE;
    }
    g_stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!g_stop) {
        return FALSE;
    }
    // Ничего не ждёт: запуск Explorer не задерживается
    g_worker = CreateThread(nullptr, 0, WorkerProc, nullptr, 0, nullptr);
    if (!g_worker) {
        CloseHandle(g_stop);
        g_stop = nullptr;
        return FALSE;
    }
    return TRUE;
}

void Wh_ModUninit() {
    if (g_worker) {
        SetEvent(g_stop);
        WaitForSingleObject(g_worker, INFINITE);
        CloseHandle(g_worker);
        g_worker = nullptr;
    }
    // Рабочий поток снимает перехват сам; на случай, если он не успел начаться
    UnhookShellThread();
    if (g_stop) {
        CloseHandle(g_stop);
        g_stop = nullptr;
    }
}
