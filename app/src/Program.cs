using System;
using System.Windows.Forms;

namespace TicketReader
{
    static class Program
    {
        [MTAThread]
        static void Main()
        {
            MainForm f = new MainForm();
            // 端末では画面いっぱいに出す (タスクバーも隠れる)
            f.FormBorderStyle = FormBorderStyle.None;
            f.WindowState = FormWindowState.Maximized;
            f.ControlBox = false;
            Application.Run(f);
        }
    }
}
