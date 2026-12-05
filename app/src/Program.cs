using System;
using System.Windows.Forms;

namespace TicketReader
{
    static class Program
    {
        [MTAThread]
        static void Main()
        {
            // 自動起動と手で起動が重なったら、後から起動したほうは何もせずに終わる
            if (!Native.FirstInstance("TicketReader.single")) return;
            MainForm f = new MainForm();
            // \Flash\Startup に TicketReader.lnk を置いて、リセット後も自動で起動する
            string exe = System.Reflection.Assembly.GetExecutingAssembly().GetName().CodeBase;
            string r = Native.InstallStartup(exe, "TicketReader");
            if (r != null) Log.Write("autostart: " + r);
            // 端末では画面いっぱいに出す。CE は最大化してもタスクバーの分だけ空けるので、
            // タスクバー (HHTaskBar) を隠してから画面全体の大きさにする。終わるときに戻す。
            Taskbar.Hide();
            f.FormBorderStyle = FormBorderStyle.None;
            f.ControlBox = false;
            f.Bounds = Screen.PrimaryScreen.Bounds;
            try { Application.Run(f); }
            finally { Taskbar.Show(); }
        }
    }
}
