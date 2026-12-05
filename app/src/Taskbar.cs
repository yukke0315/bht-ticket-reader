using System;
using System.Runtime.InteropServices;

namespace TicketReader
{
    // CE のタスクバー。起動時に隠し、設定画面 (F4 を 5 回) と終了のときに出す。
    // BHTAgent の kill (TerminateProcess) で止めたときは戻らないので、
    // そのときは TicketReader をもう一度起動して普通に終えるか、端末を再起動する。
    // PC (シミュレーター) では coredll.dll が無いので何もしない。
    public static class Taskbar
    {
        const int SW_HIDE = 0, SW_SHOW = 5;

        [DllImport("coredll.dll")] static extern IntPtr FindWindow(string cls, string name);
        [DllImport("coredll.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("coredll.dll")] static extern bool EnableWindow(IntPtr hwnd, bool enable);

        public static bool Visible = true;
        public static void Hide() { Set(false); }
        public static void Show() { Set(true); }

        static void Set(bool show)
        {
            Visible = show;
            try
            {
                IntPtr h = FindWindow("HHTaskBar", null);
                if (h == IntPtr.Zero) return;
                EnableWindow(h, show);
                ShowWindow(h, show ? SW_SHOW : SW_HIDE);
            }
            catch (Exception) { }   // 無くても動く
        }
    }
}
