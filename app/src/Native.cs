// 端末 (WinCE) の OS の機能: 二重起動の確認、自動起動の登録、ほかのアプリを止める。
// PC (シミュレーター) では coredll.dll / toolhelp.dll が無いので、どれも何もしない (例外は握りつぶす)。
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TicketReader
{
    public static class Native
    {
        [DllImport("coredll.dll", SetLastError = true)] static extern IntPtr CreateMutex(IntPtr attr, bool owner, string name);
        [DllImport("coredll.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("coredll.dll")] static extern bool TerminateProcess(IntPtr h, int code);
        [DllImport("coredll.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("coredll.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("coredll.dll")] static extern IntPtr GetForegroundWindow();

        // 窓をいちばん手前に出す。もう手前なら false
        public static bool ToFront(IntPtr hwnd)
        {
            try
            {
                if (GetForegroundWindow() == hwnd) return false;
                SetForegroundWindow(hwnd);
                return true;
            }
            catch (Exception) { return false; }
        }
        [DllImport("coredll.dll")] static extern int GetSystemPowerStatusEx2(byte[] status, int len, bool update);

        // 電池の残量 (0〜100、分からなければ -1) と、充電器につながっているか。
        // SYSTEM_POWER_STATUS_EX2 の先頭: ACLineStatus (1 = つながっている), BatteryFlag, BatteryLifePercent (255 = 不明)
        public static int Battery(out bool ac)
        {
            ac = false;
            try
            {
                byte[] b = new byte[56];
                if (GetSystemPowerStatusEx2(b, b.Length, true) == 0) return -1;
                ac = b[0] == 1;
                return b[2] <= 100 ? b[2] : -1;
            }
            catch (Exception) { return -1; }
        }

        [DllImport("toolhelp.dll")] static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
        [DllImport("toolhelp.dll")] static extern bool Process32First(IntPtr snap, byte[] pe);
        [DllImport("toolhelp.dll")] static extern bool Process32Next(IntPtr snap, byte[] pe);
        [DllImport("toolhelp.dll")] static extern bool CloseToolhelp32Snapshot(IntPtr snap);

        // 二重起動の確認。すでに動いていれば false (自動起動と手で起動が重なったとき、スキャナーを取り合わないように)
        public static bool FirstInstance(string name)
        {
            try
            {
                CreateMutex(IntPtr.Zero, true, name);
                return Marshal.GetLastWin32Error() != 183;   // ERROR_ALREADY_EXISTS
            }
            catch (Exception) { return true; }
        }

        // \Flash\Startup にショートカットを置き、リセット後も自動で立ち上がるようにする (中身が同じなら書かない)
        public static string InstallStartup(string exePath, string name)
        {
            try
            {
                if (!exePath.StartsWith(@"\")) return "端末ではない";
                string dir = @"\Flash\Startup";
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string target = exePath.IndexOf(' ') >= 0 ? "\"" + exePath + "\"" : exePath;
                string body = target.Length + "#" + target;
                string lnk = Path.Combine(dir, name + ".lnk");
                if (File.Exists(lnk))
                    using (StreamReader r = new StreamReader(lnk, Encoding.ASCII))
                        if (r.ReadToEnd() == body) return null;
                using (FileStream f = new FileStream(lnk, FileMode.Create))
                {
                    byte[] b = Encoding.ASCII.GetBytes(body);
                    f.Write(b, 0, b.Length);
                }
                return "登録した " + lnk;
            }
            catch (Exception e) { return "登録できない: " + e.Message; }
        }

        // 名前 (例 kbifCE.exe) のプロセスを止める。止めた数を返す
        public static int Kill(string exe)
        {
            int n = 0;
            try
            {
                IntPtr snap = CreateToolhelp32Snapshot(0x2 | 0x40000000, 0);
                if (snap == new IntPtr(-1)) return 0;
                byte[] pe = new byte[564];
                PutInt(pe, 0, pe.Length);
                bool ok = Process32First(snap, pe);
                while (ok)
                {
                    int pid = BitConverter.ToInt32(pe, 8);
                    string name = Encoding.Unicode.GetString(pe, 36, 520);
                    int z = name.IndexOf('\0');
                    if (z >= 0) name = name.Substring(0, z);
                    if (string.Compare(name, exe, true) == 0)
                    {
                        IntPtr h = OpenProcess(0, false, pid);
                        if (h != IntPtr.Zero)
                        {
                            if (TerminateProcess(h, 1)) n++;
                            CloseHandle(h);
                        }
                    }
                    PutInt(pe, 0, pe.Length);
                    ok = Process32Next(snap, pe);
                }
                CloseToolhelp32Snapshot(snap);
            }
            catch (Exception) { }
            return n;
        }

        static void PutInt(byte[] b, int off, int v)
        {
            b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
        }
    }
}
