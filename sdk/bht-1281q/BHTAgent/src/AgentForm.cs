// 端末側の画面（デザインの D1 待受 / D2 接続中 を 1 枚にまとめたもの）
using System;
using System.Drawing;
using System.Windows.Forms;

namespace BhtAgent
{
    class AgentForm : Form
    {
        static readonly Color Navy = Color.FromArgb(0x1B, 0x2F, 0x5B);
        static readonly Color NavyChip = Color.FromArgb(0x2C, 0x46, 0x7D);
        static readonly Color Back = Color.FromArgb(0xE3, 0xEA, 0xF2);
        static readonly Color Cyan = Color.FromArgb(0x4F, 0xC3, 0xE8);
        static readonly Color Ink = Color.FromArgb(0x1A, 0x23, 0x33);
        static readonly Color Dark = Color.FromArgb(0x1A, 0x1D, 0x22);
        static readonly Color Sub = Color.FromArgb(0xC9, 0xD3, 0xDF);
        static readonly Color KeyBg = Color.FromArgb(0xF4, 0xF7, 0xFA);
        static readonly Color Red = Color.FromArgb(0xD9, 0x46, 0x3A);
        static readonly Color BtnBg = Color.FromArgb(0xDC, 0xE2, 0xEA);

        readonly Agent agent;
        bool closingByAgent;
        public bool StartHidden;

        Panel header, band, addrBox, info, buttons;
        Label title, chip, bandMain, bandSub, addrCaption, addrValue, opsCaption;
        Label[] infoKeys = new Label[3], infoVals = new Label[3];
        ListBox ops;
        // 初期設定 (鍵がないとき): ① Wi-Fi ② ペアリングの番号
        Panel setupBox;
        Label wifiCaption, wifiValue, pairCaption, codeValue, pairHint;
        Button hideBtn, stopBtn;

        public AgentForm(Agent a)
        {
            agent = a;
            // Application.Run は画面を必ず出すので、出た直後に隠す。前にいたアプリ (整理券アプリなど) が前に戻る
            Timer hideOnce = new Timer();
            hideOnce.Interval = 1;
            hideOnce.Tick += delegate
            {
                hideOnce.Enabled = false;
                if (StartHidden) { StartHidden = false; Hide(); Agent.Log("画面を隠して起動しました"); }
            };
            hideOnce.Enabled = true;
            Text = "BHT リモート";
            BackColor = Back;
            FormBorderStyle = FormBorderStyle.None;
#if !DESKTOP
            WindowState = FormWindowState.Maximized;
#else
            ClientSize = new Size(240, 320);
#endif
            header = Box(Navy); band = Box(Color.White); addrBox = Box(Dark); info = Box(Color.White); buttons = Box(Back);
            title = Lbl(header, "BHT リモート", Color.White, true);
            chip = Lbl(header, System.Net.Dns.GetHostName(), Color.White, false);
            chip.BackColor = NavyChip;
            bandMain = Lbl(band, "", Ink, true);
            bandSub = Lbl(band, "", Ink, false);
            addrCaption = Lbl(addrBox, "この端末のアドレス", Sub, false);
            addrValue = Lbl(addrBox, "", Color.White, true);
            string[] keys = { "最後の PC", "起動時に開始", "バージョン" };
            for (int i = 0; i < 3; i++)
            {
                infoKeys[i] = Lbl(info, keys[i], Ink, true);
                infoKeys[i].BackColor = KeyBg;
                infoVals[i] = Lbl(info, "", Ink, false);
            }
            setupBox = Box(Color.White);
            wifiCaption = Lbl(setupBox, "セットアップ用 QR をスキャン", Ink, true);
            wifiValue = Lbl(setupBox, "", Ink, false);
            pairCaption = Lbl(setupBox, "QR がないとき: PC で bhtctl.py pair を実行して、この番号を入力", Ink, true);
            codeValue = Lbl(setupBox, "", Navy, true);
            codeValue.TextAlign = ContentAlignment.TopCenter;
            pairHint = Lbl(setupBox, "", Ink, false);
            opsCaption = Lbl(this, "受け付けた操作", Ink, true);
            ops = new ListBox();
            Controls.Add(ops);

            hideBtn = new Button(); hideBtn.Text = "隠す"; hideBtn.BackColor = BtnBg; hideBtn.ForeColor = Ink;
            hideBtn.Click += delegate { Hide(); };
            stopBtn = new Button(); stopBtn.Text = "停止"; stopBtn.BackColor = Red; stopBtn.ForeColor = Color.White;
            stopBtn.Click += new EventHandler(OnStop);
            buttons.Controls.Add(hideBtn); buttons.Controls.Add(stopBtn);

            Resize += delegate { DoLayout(); };
            agent.Changed += delegate { try { BeginInvoke(new EventHandler(Refresh2)); } catch { } };
            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!closingByAgent && MessageBox.Show("遠隔管理を止めますか？\n止めると PC から操作できなくなります。", "BHT リモート",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    e.Cancel = true;
            };
            DoLayout();
            Refresh2(this, EventArgs.Empty);
        }

        Panel Box(Color c) { Panel p = new Panel(); p.BackColor = c; Controls.Add(p); return p; }

        Label Lbl(Control parent, string text, Color fore, bool bold)
        {
            Label l = new Label();
            l.Text = text; l.ForeColor = fore; l.BackColor = parent.BackColor;
            l.Tag = bold;
            parent.Controls.Add(l);
            return l;
        }

        Font F(float px, bool bold)
        {
            // 画面の幅に合わせて文字を大きくする（240 幅を基準）
            float pt = px * ClientSize.Width / 240f * 0.75f;
            return new Font(Font.Name, Math.Max(6f, pt), bold ? FontStyle.Bold : FontStyle.Regular);
        }

        void Place(Control c, int x, int y, int w, int h, float px)
        {
            c.Bounds = new Rectangle(x, y, w, h);
            // CF では Panel に Font を設定できない（NotSupportedException）
            if (c is Label) c.Font = F(px, (bool)c.Tag);
            else if (c is Button || c is ListBox) c.Font = F(px, c is Button);
        }

        void DoLayout()
        {
            int W = ClientSize.Width, H = ClientSize.Height;
            float s = W / 240f;
            int u = (int)(6 * s);               // 余白
            int y = 0;
            int hh = (int)(26 * s);
            Place(header, 0, y, W, hh, 12);
            Place(title, u, (int)(5 * s), W / 2, hh - (int)(6 * s), 12);
            Place(chip, W - (int)(84 * s), (int)(5 * s), (int)(78 * s), hh - (int)(10 * s), 10);
            y += hh;

            int bh = (int)(32 * s);
            Place(band, 0, y, W, bh, 15);
            Place(bandMain, u, (int)(7 * s), (int)(62 * s), bh - (int)(8 * s), 15);
            Place(bandSub, u + (int)(64 * s), (int)(10 * s), W - u * 2 - (int)(64 * s), bh - (int)(12 * s), 10);
            y += bh + u;

            int ah = (int)(40 * s);
            Place(addrBox, u, y, W - u * 2, ah, 10);
            Place(addrCaption, (int)(8 * s), (int)(3 * s), W - u * 4, (int)(14 * s), 9);
            Place(addrValue, (int)(8 * s), (int)(17 * s), W - u * 4, (int)(21 * s), 15);
            y += ah + u;

            int rh = (int)(22 * s), kw = (int)(80 * s);
            Place(info, u, y, W - u * 2, rh * 3 + 2, 10);
            for (int i = 0; i < 3; i++)
            {
                Place(infoKeys[i], 0, i * (rh + 1), kw, rh, 10);
                Place(infoVals[i], kw + (int)(6 * s), i * (rh + 1) + (int)(3 * s), W - u * 2 - kw - (int)(8 * s), rh - (int)(3 * s), 10);
            }
            y += rh * 3 + 2 + u;

            int btnH = (int)(36 * s);
            // 初期設定の枠は、情報の表と操作の一覧の場所に重ねる
            int sy = y - (rh * 3 + 2 + u);
            Place(setupBox, u, sy, W - u * 2, H - btnH - u * 2 - sy, 10);
            int iw = W - u * 4;
            Place(wifiCaption, u, (int)(4 * s), iw, (int)(16 * s), 11);
            Place(wifiValue, u, (int)(21 * s), iw, (int)(30 * s), 10);
            Place(pairCaption, u, (int)(56 * s), iw, (int)(30 * s), 10);
            Place(codeValue, 0, (int)(88 * s), W - u * 2, (int)(42 * s), 30);
            Place(pairHint, u, (int)(132 * s), iw, (int)(30 * s), 9);
            Place(opsCaption, u, y, W - u * 2, (int)(16 * s), 10);
            y += (int)(17 * s);
            int listBottom = H - btnH - u * 2;
            Place(ops, u, y, W - u * 2, Math.Max(20, listBottom - y), 10);

            Place(buttons, 0, H - btnH - u, W, btnH + u, 11);
            int bw = (W - u * 3) / 2;
            Place(hideBtn, u, 0, bw, btnH, 11);
            Place(stopBtn, u * 2 + bw, 0, bw, btnH, 11);
        }

        void Refresh2(object sender, EventArgs e)
        {
            Setup su = agent.Setup;
            setupBox.Visible = su != null;
            info.Visible = ops.Visible = opsCaption.Visible = su == null;
            if (su != null)
            {
                band.BackColor = bandMain.BackColor = bandSub.BackColor = Color.White;
                bandMain.Text = "初期設定";
                bandSub.Text = "Wi-Fi とペアリング";
                addrValue.Text = Agent.HasNetwork() ? string.Join(" / ", Agent.Addresses()) : "Wi-Fi につながっていません";
                wifiValue.Text = su.WifiState;
                string c = su.Code;
                codeValue.Text = c.Length == 6 ? c.Substring(0, 3) + " " + c.Substring(3) : "……";
                pairHint.Text = c.Length == 6 ? "番号は他の人に見せないでください" : "番号を作っています";
                if (setupBox.Visible) setupBox.BringToFront();
                return;
            }
            bool connected = agent.Status == "接続中";
            band.BackColor = bandMain.BackColor = bandSub.BackColor = connected ? Cyan : Color.White;
            bandMain.Text = agent.Status;
            bandSub.Text = connected ? agent.LastPc : "PC からの接続を待っています";
            addrValue.Text = string.Join(" / ", Agent.Addresses()) + ":" + Agent.Port;
            infoVals[0].Text = agent.LastPc;
            infoVals[1].Text = agent.StartupEnabled ? "する" : "しない";
            infoVals[2].Text = Agent.Version;
            ops.Items.Clear();
            lock (agent.Ops) foreach (string o in agent.Ops) ops.Items.Add(o);
        }

        void OnStop(object sender, EventArgs e) { Close(); }

        public void ShowFront(object sender, EventArgs e)
        {
            Show();
            BringToFront();
            Activate();
        }

        public void CloseFromAgent(object sender, EventArgs e)
        {
            closingByAgent = true;
            Close();
        }
    }
}
