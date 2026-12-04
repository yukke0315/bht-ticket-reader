/*
 * probe.exe -- 実機で最初に確かめるための Hello World 兼 調査ツール。
 *
 * 確かめること:
 *   1. CeGCC で作った .exe が起動するか        -> 画面が出れば OK
 *   2. 日本語が表示できるか                     -> 上の行が文字化けしないか
 *   3. キーがどの仮想キーコードで届くか         -> 押したキーが下に流れる
 *   4. ウェッジ: QR を読むと Edit に文字と改行が入るか
 *                                               -> "SCAN" 行に読んだ文字列が出る
 *      キー間の時間 (ms) も出すので、スキャンと手打ちを見分けるしきい値の参考にする
 *
 * 画面とログ (exe と同じフォルダーの probe.log) の両方に同じ内容を書く。
 */
#include <windows.h>

#define ID_EDIT   100
#define ID_EXIT   101
#define LOG_LINES 14
#define LINE_LEN  80

static HINSTANCE g_inst;
static HWND      g_main, g_edit, g_exit;
static WNDPROC   g_editProc;
static HFONT     g_fontBig, g_fontSmall;
static WCHAR     g_lines[LOG_LINES][LINE_LEN];
static int       g_lineCount;
static DWORD     g_lastKeyTick;
static HANDLE    g_logFile = INVALID_HANDLE_VALUE;

/* CE の coredll には lstrcpyn などが無いので自前で */
static void CopyW(WCHAR *dst, const WCHAR *src, int size)
{
    int i;
    for (i = 0; i < size - 1 && src[i]; i++) dst[i] = src[i];
    dst[i] = 0;
}

/* ---- ログ ------------------------------------------------------------ */

static void OpenLogFile(void)
{
    WCHAR path[MAX_PATH];
    WCHAR *slash;
    DWORD n = GetModuleFileNameW(NULL, path, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return;
    /* CE にはカレントディレクトリが無いので、exe の場所を基準にする */
    slash = path + n;
    while (slash > path && *slash != L'\\') slash--;
    CopyW(slash + 1, L"probe.log", MAX_PATH - (int)(slash + 1 - path));
    g_logFile = CreateFileW(path, GENERIC_WRITE, FILE_SHARE_READ, NULL,
                            OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (g_logFile != INVALID_HANDLE_VALUE)
        SetFilePointer(g_logFile, 0, NULL, FILE_END);
}

static void WriteLogFile(const WCHAR *line)
{
    char buf[LINE_LEN * 3 + 4];
    int len;
    DWORD written;
    if (g_logFile == INVALID_HANDLE_VALUE) return;
    len = WideCharToMultiByte(CP_UTF8, 0, line, -1, buf, sizeof(buf) - 2, NULL, NULL);
    if (len <= 0) return;
    len--;                       /* 終端の NUL を除く */
    buf[len++] = '\r';
    buf[len++] = '\n';
    WriteFile(g_logFile, buf, len, &written, NULL);
    FlushFileBuffers(g_logFile); /* 落ちても直前まで残るように毎行フラッシュ */
}

static void Log(const WCHAR *line)
{
    int i;
    WriteLogFile(line);
    if (g_lineCount == LOG_LINES) {
        for (i = 1; i < LOG_LINES; i++) CopyW(g_lines[i - 1], g_lines[i], LINE_LEN);
        g_lineCount--;
    }
    CopyW(g_lines[g_lineCount++], line, LINE_LEN);
    if (g_main) InvalidateRect(g_main, NULL, TRUE);
}

/* 前のキーからの経過時間 (ms)。最初のキーは 0 */
static DWORD KeyGap(void)
{
    DWORD now = GetTickCount();
    DWORD gap = g_lastKeyTick ? now - g_lastKeyTick : 0;
    g_lastKeyTick = now;
    return gap;
}

/* ---- Edit のサブクラス: キーを全部記録してから本来の処理へ ---------- */

static LRESULT CALLBACK EditProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    WCHAR line[LINE_LEN];

    switch (msg) {
    case WM_KEYDOWN:
        wsprintfW(line, L"DOWN vk=0x%02X sc=0x%02X +%lums",
                  (unsigned)wp, (unsigned)((lp >> 16) & 0xFF), KeyGap());
        Log(line);
        if (wp == VK_RETURN) {
            WCHAR text[LINE_LEN - 16];
            int n = GetWindowTextW(h, text, LINE_LEN - 16);
            wsprintfW(line, L"SCAN len=%d [%s]", n, text);
            Log(line);
            SetWindowTextW(h, L"");
            return 0;
        }
        break;
    case WM_KEYUP:
        wsprintfW(line, L"  up vk=0x%02X", (unsigned)wp);
        Log(line);
        break;
    case WM_CHAR:
        if (wp < 0x20)
            wsprintfW(line, L"CHAR ctrl 0x%02X", (unsigned)wp);
        else
            wsprintfW(line, L"CHAR '%c' 0x%04X", (WCHAR)wp, (unsigned)wp);
        Log(line);
        if (wp == L'\r' || wp == L'\n') return 0; /* 1 行 Edit のビープを止める */
        break;
    }
    return CallWindowProcW(g_editProc, h, msg, wp, lp);
}

/* ---- メインウィンドウ ------------------------------------------------ */

static HFONT MakeFont(int height, int weight)
{
    LOGFONTW lf;
    ZeroMemory(&lf, sizeof(lf));
    lf.lfHeight = -height;
    lf.lfWeight = weight;
    lf.lfCharSet = DEFAULT_CHARSET;
    lf.lfQuality = DEFAULT_QUALITY;
    /* CE には CreateFontW が無いので Indirect 版を使う */
    return CreateFontIndirectW(&lf);
}

static void OnPaint(HWND h)
{
    PAINTSTRUCT ps;
    RECT rc, r;
    HDC dc = BeginPaint(h, &ps);
    int i, y;

    GetClientRect(h, &rc);
    SetBkMode(dc, TRANSPARENT);

    SelectObject(dc, g_fontBig);
    r = rc; r.top = 4; r.bottom = 44;
    DrawTextW(dc, L"Hello BHT  0042番 登録3人", -1, &r, DT_CENTER | DT_SINGLELINE | DT_VCENTER);

    SelectObject(dc, g_fontSmall);
    r = rc; r.top = 44; r.bottom = 66;
    DrawTextW(dc, L"日本語テスト：整理券・体験開始・使用済み", -1, &r, DT_CENTER | DT_SINGLELINE | DT_VCENTER);

    y = 116;
    for (i = 0; i < g_lineCount; i++) {
        r.left = 6; r.right = rc.right - 6; r.top = y; r.bottom = y + 20;
        DrawTextW(dc, g_lines[i], -1, &r, DT_LEFT | DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX);
        y += 20;
    }
    EndPaint(h, &ps);
}

static LRESULT CALLBACK MainProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_CREATE: {
        RECT rc;
        GetClientRect(h, &rc);
        g_edit = CreateWindowExW(0, L"EDIT", L"",
                                 WS_CHILD | WS_VISIBLE | WS_BORDER | ES_AUTOHSCROLL,
                                 6, 72, rc.right - 6 - 6 - 90, 36, h, (HMENU)ID_EDIT, g_inst, NULL);
        g_exit = CreateWindowExW(0, L"BUTTON", L"EXIT",
                                 WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON,
                                 rc.right - 90, 72, 84, 36, h, (HMENU)ID_EXIT, g_inst, NULL);
        SendMessageW(g_edit, WM_SETFONT, (WPARAM)g_fontBig, TRUE);
        SendMessageW(g_exit, WM_SETFONT, (WPARAM)g_fontBig, TRUE);
        g_editProc = (WNDPROC)SetWindowLongW(g_edit, GWL_WNDPROC, (LONG)EditProc);
        SetFocus(g_edit);
        return 0;
    }
    case WM_COMMAND:
        if (LOWORD(wp) == ID_EXIT) {
            DestroyWindow(h);
            return 0;
        }
        break;
    case WM_ACTIVATE:
        if (LOWORD(wp) != WA_INACTIVE && g_edit) SetFocus(g_edit);
        break;
    case WM_PAINT:
        OnPaint(h);
        return 0;
    case WM_DESTROY:
        Log(L"--- exit ---");
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(h, msg, wp, lp);
}

int WINAPI WinMain(HINSTANCE inst, HINSTANCE prev, LPWSTR cmd, int show)
{
    WNDCLASSW wc;
    MSG m;
    OSVERSIONINFOW ver;
    WCHAR line[LINE_LEN];
    int cx = GetSystemMetrics(SM_CXSCREEN);
    int cy = GetSystemMetrics(SM_CYSCREEN);
    (void)prev; (void)cmd;

    g_inst = inst;
    OpenLogFile();
    Log(L"--- probe start ---");
    ver.dwOSVersionInfoSize = sizeof(ver);
    if (GetVersionExW(&ver)) {
        wsprintfW(line, L"OS %lu.%lu build %lu", ver.dwMajorVersion, ver.dwMinorVersion, ver.dwBuildNumber);
        Log(line);
    }
    wsprintfW(line, L"screen %dx%d", cx, cy);
    Log(line);

    g_fontBig = MakeFont(28, FW_BOLD);
    g_fontSmall = MakeFont(16, FW_NORMAL);

    ZeroMemory(&wc, sizeof(wc));
    wc.lpfnWndProc = MainProc;
    wc.hInstance = inst;
    wc.hbrBackground = (HBRUSH)GetStockObject(WHITE_BRUSH);
    wc.lpszClassName = L"BhtProbe";
    if (!RegisterClassW(&wc)) return 1;

    /* 画面いっぱいのポップアップ (タスクバーは今は隠さない) */
    g_main = CreateWindowExW(0, L"BhtProbe", L"BHT probe", WS_POPUP | WS_VISIBLE,
                             0, 0, cx, cy, NULL, NULL, inst, NULL);
    if (!g_main) return 1;
    ShowWindow(g_main, show);
    UpdateWindow(g_main);
    Log(L"ready: press keys / scan a QR");

    while (GetMessageW(&m, NULL, 0, 0)) {
        TranslateMessage(&m);
        DispatchMessageW(&m);
    }
    if (g_logFile != INVALID_HANDLE_VALUE) CloseHandle(g_logFile);
    return (int)m.wParam;
}
