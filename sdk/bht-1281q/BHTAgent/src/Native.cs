// OS 依存の処理。端末 (Windows CE / coredll) と PC シミュレータ (DESKTOP) で中身を切り替える。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace BhtAgent
{
    static class Native
    {
#if !DESKTOP
        const string CORE = "coredll.dll";

        [DllImport(CORE)] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport(CORE)] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport(CORE)] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport(CORE)] static extern bool DeleteDC(IntPtr hdc);
        [DllImport(CORE)] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport(CORE)] static extern bool DeleteObject(IntPtr obj);
        [DllImport(CORE)] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport(CORE)] static extern IntPtr CreateDIBSection(IntPtr hdc, byte[] bmi, int usage, out IntPtr bits, IntPtr sec, int off);
        [DllImport(CORE)] static extern int GetSystemMetrics(int i);
        [DllImport(CORE)] static extern void keybd_event(byte vk, byte scan, int flags, int extra);
        [DllImport(CORE)] static extern void mouse_event(int flags, int dx, int dy, int data, int extra);
        [DllImport(CORE)] static extern bool PostKeybdMessage(IntPtr hwnd, uint vk, uint state, uint count, uint[] states, uint[] chars);
        [DllImport(CORE)] static extern void SystemIdleTimerReset();
        [DllImport(CORE)] static extern bool GetSystemPowerStatusEx(byte[] status, bool update);
        [DllImport(CORE)] static extern void GlobalMemoryStatus(byte[] ms);
        [DllImport(CORE)] static extern bool SetLocalTime(ushort[] st);
        [DllImport(CORE)] static extern int SetSystemPowerState(string name, int state, int options);
        [DllImport(CORE, SetLastError = true)] static extern IntPtr CreateMutex(IntPtr attr, bool owner, string name);
        [DllImport(CORE, SetLastError = true)] static extern IntPtr CreateEvent(IntPtr attr, bool manual, bool initial, string name);
        [DllImport(CORE)] static extern bool EventModify(IntPtr h, int func);
        [DllImport(CORE)] static extern int WaitForSingleObject(IntPtr h, int ms);
        [DllImport(CORE)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport(CORE)] static extern bool TerminateProcess(IntPtr h, int code);
        [DllImport(CORE)] static extern bool CloseHandle(IntPtr h);
        [DllImport("toolhelp.dll")] static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
        [DllImport("toolhelp.dll")] static extern bool Process32First(IntPtr snap, byte[] pe);
        [DllImport("toolhelp.dll")] static extern bool Process32Next(IntPtr snap, byte[] pe);
        [DllImport("toolhelp.dll")] static extern bool CloseToolhelp32Snapshot(IntPtr snap);

        public static bool IsDevice { get { return true; } }

        // 画面を 24bit BMP で返す
        public static byte[] Screenshot()
        {
            int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            byte[] bmi = new byte[40];
            PutInt(bmi, 0, 40); PutInt(bmi, 4, w); PutInt(bmi, 8, h);
            bmi[12] = 1; bmi[14] = 24;
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr bits;
            IntPtr dib = CreateDIBSection(screen, bmi, 0, out bits, IntPtr.Zero, 0);
            IntPtr old = SelectObject(mem, dib);
            BitBlt(mem, 0, 0, w, h, screen, 0, 0, 0x00CC0020);
            int stride = (w * 3 + 3) & ~3;
            byte[] pixels = new byte[stride * h];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            SelectObject(mem, old);
            DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
            return Bmp.Wrap(bmi, pixels);
        }

        public static void Key(byte vk, int mode)   // mode 0: 押して離す, 1: 押す, 2: 離す
        {
            if (mode != 2) keybd_event(vk, 0, 0, 0);
            if (mode != 1) keybd_event(vk, 0, 2, 0);
        }

        public static void Tap(int x, int y)
        {
            int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            int ax = x * 65535 / Math.Max(1, w - 1), ay = y * 65535 / Math.Max(1, h - 1);
            mouse_event(0x8000 | 0x0001, ax, ay, 0, 0);
            mouse_event(0x8000 | 0x0002, ax, ay, 0, 0);
            mouse_event(0x8000 | 0x0004, ax, ay, 0, 0);
        }

        // フォーカスのある入力欄に文字を打ち込む（日本語も可）
        public static void TypeText(string s)
        {
            const uint Down = 0x0080, NoChar = 0x10000;
            foreach (char c in s)
            {
                uint[] ch = { c };
                PostKeybdMessage(new IntPtr(-1), 0, Down, 1, new uint[] { Down }, ch);
                PostKeybdMessage(new IntPtr(-1), 0, Down | NoChar, 1, new uint[] { Down | NoChar }, ch);
            }
        }

        public static void KeepAwake() { SystemIdleTimerReset(); }

        // AC 接続 (クレードル), 電池残量 % (255 は不明)
        public static void Power(out bool ac, out int percent)
        {
            byte[] b = new byte[24];
            GetSystemPowerStatusEx(b, true);
            ac = b[0] == 1;
            percent = b[2];
        }

        public static void Memory(out long totalPhys, out long availPhys)
        {
            byte[] b = new byte[32];
            PutInt(b, 0, 32);
            GlobalMemoryStatus(b);
            totalPhys = (uint)BitConverter.ToInt32(b, 8);
            availPhys = (uint)BitConverter.ToInt32(b, 12);
        }

        public static void SetTime(DateTime t)
        {
            ushort[] st = { (ushort)t.Year, (ushort)t.Month, (ushort)t.DayOfWeek, (ushort)t.Day,
                            (ushort)t.Hour, (ushort)t.Minute, (ushort)t.Second, 0 };
            if (!SetLocalTime(st)) throw new Exception("時刻を設定できません");
        }

        public static void Reboot() { SetSystemPowerState(null, 0x00800000, 0x1000); }

        // CF はソケット待ちのスレッドが残ると exe が解放されないので、確実にプロセスを終わらせる
        public static void ExitNow() { TerminateProcess(new IntPtr(0x42), 0); }   // 0x42 = GetCurrentProcess()

        public static List<string[]> Processes()
        {
            List<string[]> list = new List<string[]>();
            IntPtr snap = CreateToolhelp32Snapshot(0x2 | 0x40000000, 0);
            if (snap == new IntPtr(-1)) throw new Exception("プロセス一覧を取れません");
            byte[] pe = new byte[564];
            PutInt(pe, 0, pe.Length);
            bool ok = Process32First(snap, pe);
            while (ok)
            {
                int pid = BitConverter.ToInt32(pe, 8);
                int threads = BitConverter.ToInt32(pe, 20);
                string exe = Encoding.Unicode.GetString(pe, 36, 520);
                int z = exe.IndexOf('\0');
                if (z >= 0) exe = exe.Substring(0, z);
                list.Add(new string[] { pid.ToString(), exe, threads.ToString() });
                PutInt(pe, 0, pe.Length);
                ok = Process32Next(snap, pe);
            }
            CloseToolhelp32Snapshot(snap);
            return list;
        }

        public static void Kill(int pid)
        {
            IntPtr h = OpenProcess(0, false, pid);
            if (h == IntPtr.Zero) throw new Exception("プロセスが見つかりません: " + pid);
            bool ok = TerminateProcess(h, 1);
            CloseHandle(h);
            if (!ok) throw new Exception("終了できません: " + pid);
        }

        // 二重起動の確認。すでに動いていれば false
        public static bool FirstInstance(string name)
        {
            CreateMutex(IntPtr.Zero, true, name);
            return Marshal.GetLastWin32Error() != 183;
        }

        public static IntPtr NamedEvent(string name) { return CreateEvent(IntPtr.Zero, false, false, name); }
        public static void Signal(IntPtr ev) { EventModify(ev, 3); }
        public static bool Wait(IntPtr ev, int ms) { return WaitForSingleObject(ev, ms) == 0; }
#else
        // ---------------- PC シミュレータ用 ----------------
        public static bool IsDevice { get { return false; } }

        public static byte[] Screenshot()
        {
            System.Drawing.Rectangle r = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            int w = Math.Min(r.Width, 480), h = Math.Min(r.Height, 640);
            using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(w, h))
            {
                using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
                    g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
                System.IO.MemoryStream ms = new System.IO.MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Bmp);
                return ms.ToArray();
            }
        }
        public static void Key(byte vk, int mode) { }
        public static void Tap(int x, int y) { }
        public static void TypeText(string s) { }
        public static void KeepAwake() { }
        public static void Power(out bool ac, out int percent) { ac = true; percent = 100; }
        public static void Memory(out long totalPhys, out long availPhys) { totalPhys = 0; availPhys = 0; }
        public static void SetTime(DateTime t) { }
        public static void Reboot() { }
        public static void ExitNow() { Environment.Exit(0); }
        public static List<string[]> Processes()
        {
            List<string[]> list = new List<string[]>();
            foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcesses())
                list.Add(new string[] { p.Id.ToString(), p.ProcessName, p.Threads.Count.ToString() });
            return list;
        }
        public static void Kill(int pid) { System.Diagnostics.Process.GetProcessById(pid).Kill(); }
        static System.Threading.Mutex mutex;
        public static bool FirstInstance(string name) { bool created; mutex = new System.Threading.Mutex(true, name, out created); return created; }
        public static IntPtr NamedEvent(string name) { return IntPtr.Zero; }
        public static void Signal(IntPtr ev) { }
        public static bool Wait(IntPtr ev, int ms) { System.Threading.Thread.Sleep(ms); return false; }
#endif

        public static void PutInt(byte[] b, int off, int v)
        {
            b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
        }
    }

    static class Bmp
    {
        // BITMAPINFOHEADER と画素から .bmp ファイルを組み立てる
        public static byte[] Wrap(byte[] info, byte[] pixels)
        {
            byte[] f = new byte[14 + info.Length + pixels.Length];
            f[0] = (byte)'B'; f[1] = (byte)'M';
            Native.PutInt(f, 2, f.Length);
            Native.PutInt(f, 10, 14 + info.Length);
            Buffer.BlockCopy(info, 0, f, 14, info.Length);
            Buffer.BlockCopy(pixels, 0, f, 14 + info.Length, pixels.Length);
            return f;
        }
    }
}
