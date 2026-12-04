using System;
using System.Windows.Forms;

namespace RfidReader
{
    static class Program
    {
        [MTAThread]
        static void Main()
        {
            Application.Run(new MainForm());
        }
    }
}
