// PC 上で整理券リーダーの画面を動かすシミュレーター。
//   TicketSim.exe                 普通に起動 (横に操作パネルが出る)
//   TicketSim.exe --script X.txt  スクリプトどおりに操作して終わる (tests/run_sim.py が使う)
//
// スクリプトの命令 (1 行 1 つ、# はコメント):
//   scan <QR の中身>     トリガーを引いて読ませる
//   key <名前>           端末のキー (1..9, 0, BKSP, ESC, ENT, ↑, ↓ や Keys の名前)
//   idle                 通信が終わるまで待つ (最大 10 秒)
//   wait <ミリ秒>
//   expect <画面名>      Wait / Lookup / Confirm / Starting / Result / Fetch / Call / List / Calling / Settings
//                        でなければ失敗として数える
//   shot <ファイル.png>  端末の画面だけを保存する
//   admin <URL>          偽の受付 API の管理 API を POST で叩く (例 admin http://127.0.0.1:18787/admin/fail?rate=1)
//   clock <HH:MM>        端末の時計 (画面右上の表示) を今日のその時刻にずらす
// 終わったら、失敗の数を終了コードにして閉じる。ticket.log に "sim:" 行で経過を残す。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace TicketReader
{
    static class SimProgram
    {
        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();

            MainForm device = new MainForm();
            device.FormBorderStyle = FormBorderStyle.FixedSingle;
            device.MaximizeBox = false;
            device.ClientSize = new Size(320, 480);   // BHT-1200 の標準解像度 HVGA
            device.StartPosition = FormStartPosition.Manual;
            device.Location = new Point(100, 100);
            device.Text = "BHT-1281Q (320x480) - 整理券リーダー";

            SimPanel panel = new SimPanel(device);
            panel.StartPosition = FormStartPosition.Manual;
            device.Load += delegate
            {
                panel.Location = new Point(device.Right + 8, device.Top);
                panel.Show(device);
            };

            int failures = 0;
            if (args.Length >= 2 && args[0] == "--script")
            {
                string[] lines = File.ReadAllLines(args[1]);
                int pc = 0, waitUntil = 0;
                bool waitingIdle = false;
                Timer t = new Timer { Interval = 50 };
                t.Tick += delegate
                {
                    int now = Environment.TickCount;
                    if (now - waitUntil < 0) return;
                    if (waitingIdle)
                    {
                        if (device.Busy && now - waitUntil < 10000) return;
                        waitingIdle = false;
                    }
                    while (pc < lines.Length)
                    {
                        string line = lines[pc++].Trim();
                        if (line.Length == 0 || line[0] == '#') continue;
                        int sp = line.IndexOf(' ');
                        string cmd = sp < 0 ? line : line.Substring(0, sp);
                        string arg = sp < 0 ? "" : line.Substring(sp + 1).Trim();
                        Log.Write("sim: " + line);
                        switch (cmd)
                        {
                            case "scan":
                                if (!DNWA.BHTCL.Scanner.Inject(arg)) { failures++; Log.Write("sim FAIL scanner not ready"); }
                                waitUntil = now + 200;
                                return;
                            case "key":
                                device.SimKey(SimPanel.ToKey(arg));
                                waitUntil = now + 150;
                                return;
                            case "idle":
                                waitingIdle = true;
                                waitUntil = now;
                                return;
                            case "wait":
                                waitUntil = now + int.Parse(arg);
                                return;
                            case "expect":
                                if (device.ScreenName != arg)
                                {
                                    failures++;
                                    Log.Write("sim FAIL line " + pc + ": expected " + arg + " but " + device.ScreenName);
                                }
                                break;
                            case "clock":
                                string[] hm = arg.Split(':');
                                DateTime want = DateTime.Today.AddHours(int.Parse(hm[0])).AddMinutes(int.Parse(hm[1]));
                                Clock.Offset = want - DateTime.Now;
                                break;
                            case "admin":
                                try
                                {
                                    using (System.Net.WebClient wc = new System.Net.WebClient())
                                        wc.UploadString(arg, "");
                                }
                                catch (Exception ex) { failures++; Log.Write("sim FAIL admin: " + ex.Message); }
                                break;
                            case "shot":
                                device.Refresh();
                                // DrawToBitmap は枠ごと描くので、窓全体を描いてから画面 (クライアント領域) だけ切り出す
                                using (Bitmap whole = new Bitmap(device.Width, device.Height))
                                {
                                    device.DrawToBitmap(whole, new Rectangle(Point.Empty, device.Size));
                                    Point c = device.PointToScreen(Point.Empty);
                                    Rectangle client = new Rectangle(c.X - device.Left, c.Y - device.Top,
                                                                     device.ClientSize.Width, device.ClientSize.Height);
                                    using (Bitmap bmp = whole.Clone(client, whole.PixelFormat))
                                        bmp.Save(arg, ImageFormat.Png);
                                }
                                break;
                            default:
                                failures++;
                                Log.Write("sim FAIL unknown command: " + line);
                                break;
                        }
                    }
                    t.Stop();
                    Log.Write("sim: done, failures=" + failures);
                    device.Close();
                };
                device.Shown += delegate { t.Start(); };
            }

            Application.Run(device);
            return failures;
        }
    }
}
