// PC 上で RfidReader の画面を動かすシミュレータの起動部。
//   RfidSim.exe            普通に起動
//   RfidSim.exe --shot X   トリガを 2 秒押したあと、画面を X(.png) に保存して終了
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace RfidReader
{
    static class SimProgram
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();

            MainForm device = new MainForm();
            device.FormBorderStyle = FormBorderStyle.FixedSingle;
            device.MaximizeBox = false;
            device.ClientSize = new Size(320, 480);   // BHT-1200 の標準解像度 HVGA
            device.StartPosition = FormStartPosition.Manual;
            device.Location = new Point(100, 100);
            device.Text = "BHT-1281Q (HVGA 320x480) - " + device.Text;

            SimPanel panel = new SimPanel();
            panel.StartPosition = FormStartPosition.Manual;
            device.Load += delegate
            {
                panel.Location = new Point(device.Right + 8, device.Top);
                panel.Show(device);
            };

            if (args.Length >= 2 && args[0] == "--shot")
            {
                string path = args[1];
                bool qr = args.Length >= 3 && args[2] == "qr";
                Timer t = new Timer { Interval = 500 };
                int step = 0;
                t.Tick += delegate
                {
                    step++;
                    if (qr)
                    {
                        // QR モード: ふつうの QR を 1 回、SQRC を 1 回読ませる
                        if (step == 1) { device.Activate(); ClickButton(device, "QR"); }
                        if (step == 2) SimPanel.SetTrigger(true);
                        if (step == 3) SimPanel.SetTrigger(false);
                        if (step == 4) SimPanel.SetQr("MEMBER-0815 山田 様", "会員ランク:Gold / 有効期限:2027-03-31");
                        if (step == 5) SimPanel.SetTrigger(true);
                        if (step == 6) SimPanel.SetTrigger(false);
                    }
                    else
                    {
                        if (step == 1) { device.Activate(); SimPanel.SetTrigger(true); }
                        if (step == 5) SimPanel.SetTrigger(false);
                    }
                    if (step == 7)
                    {
                        t.Stop();
                        Rectangle r = Rectangle.Union(device.Bounds, panel.Bounds);
                        using (Bitmap bmp = new Bitmap(r.Width, r.Height))
                        {
                            using (Graphics g = Graphics.FromImage(bmp))
                            {
                                g.Clear(Color.FromArgb(240, 240, 240));
                                g.CopyFromScreen(device.Location, new Point(device.Left - r.Left, device.Top - r.Top), device.Size);
                                g.CopyFromScreen(panel.Location, new Point(panel.Left - r.Left, panel.Top - r.Top), panel.Size);
                            }
                            bmp.Save(path, ImageFormat.Png);
                        }
                        device.Close();
                    }
                };
                device.Shown += delegate { t.Start(); };
            }

            Application.Run(device);
        }

        private static void ClickButton(Form f, string text)
        {
            foreach (Control c in f.Controls)
            {
                Button b = c as Button;
                if (b != null && b.Text == text) { b.PerformClick(); return; }
            }
        }
    }
}
