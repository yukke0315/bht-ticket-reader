// シミュレータの操作パネル。端末のトリガ、周りにあるタグの枚数、距離を操作する。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace RfidReader
{
    public class SimTag
    {
        private static readonly Random rnd = new Random();
        public byte[] Uii;
        public double OffsetDb;     // タグごとの感度差

        public short SampleRssi()
        {
            double dbm = SimPanel.BaseRssi() + OffsetDb + (rnd.NextDouble() - 0.5) * 4.0;
            return (short)Math.Round(dbm * 10);
        }

        public bool Hit()
        {
            return rnd.NextDouble() < SimPanel.ReadProbability();
        }
    }

    public class SimPanel : Form
    {
        private static SimPanel instance;
        private static readonly List<SimTag> tags = new List<SimTag>();

        public static bool TriggerDown;
        public static bool Beep;

        private readonly Button btnTrigger;
        private readonly CheckBox chkHold;
        private readonly NumericUpDown numTags;
        private readonly TrackBar trkDist;
        private readonly Label lblDist;
        private readonly Label lblLed;
        private readonly CheckBox chkBeep;
        private readonly TextBox txtQr;
        private readonly TextBox txtSecret;

        public static string QrText { get { return instance == null ? "" : instance.txtQr.Text; } }
        public static string QrSecret { get { return instance == null ? "" : instance.txtSecret.Text; } }

        static SimPanel()
        {
            Random r = new Random(1281);
            for (int i = 0; i < 20; i++)
            {
                byte[] uii = new byte[12];
                uii[0] = 0xE2; uii[1] = 0x80; uii[2] = 0x68; uii[3] = 0x94;
                for (int k = 4; k < 12; k++) uii[k] = (byte)r.Next(256);
                tags.Add(new SimTag { Uii = uii, OffsetDb = (r.NextDouble() - 0.5) * 8.0 });
            }
        }

        public SimPanel()
        {
            instance = this;
            Text = "シミュレータ操作";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ClientSize = new Size(240, 300);
            Font = new Font("Yu Gothic UI", 9F);

            btnTrigger = new Button { Text = "トリガ（押している間）", Location = new Point(12, 12), Size = new Size(216, 48) };
            btnTrigger.MouseDown += delegate { TriggerDown = true; };
            btnTrigger.MouseUp += delegate { TriggerDown = chkHold.Checked; };

            chkHold = new CheckBox { Text = "トリガを押しっぱなしにする", Location = new Point(12, 66), AutoSize = true };
            chkHold.CheckedChanged += delegate { TriggerDown = chkHold.Checked; };

            Label l1 = new Label { Text = "近くにあるタグの枚数", Location = new Point(12, 100), AutoSize = true };
            numTags = new NumericUpDown { Location = new Point(160, 97), Width = 68, Minimum = 0, Maximum = tags.Count, Value = 5 };

            lblDist = new Label { Location = new Point(12, 134), AutoSize = true };
            trkDist = new TrackBar { Location = new Point(8, 152), Width = 224, Minimum = 10, Maximum = 400, TickFrequency = 30, Value = 50 };
            trkDist.ValueChanged += delegate { UpdateDist(); };

            lblLed = new Label { Location = new Point(12, 210), Size = new Size(216, 26), TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle };
            chkBeep = new CheckBox { Text = "読取音を鳴らす", Location = new Point(12, 248), AutoSize = true };
            chkBeep.CheckedChanged += delegate { Beep = chkBeep.Checked; };

            // QR モードでトリガを押したときに読ませるコードの中身
            Label l2 = new Label { Text = "QRの中身（QRモード用）", Location = new Point(12, 282), AutoSize = true };
            txtQr = new TextBox { Location = new Point(12, 300), Size = new Size(216, 44), Multiline = true, Text = "ROBOT-EXP-2026-0042\r\n受付番号 42 / ブースA" };
            Label l3 = new Label { Text = "SQRCの非公開部（空ならふつうのQR）", Location = new Point(12, 350), AutoSize = true };
            txtSecret = new TextBox { Location = new Point(12, 368), Size = new Size(216, 22) };

            Controls.AddRange(new Control[] { btnTrigger, chkHold, l1, numTags, lblDist, trkDist, lblLed, chkBeep, l2, txtQr, l3, txtSecret });
            ClientSize = new Size(240, 402);
            UpdateDist();
            SetLed(false);
        }

        private void UpdateDist()
        {
            lblDist.Text = "タグまでの距離: " + trkDist.Value + " cm";
        }

        public static IEnumerable<SimTag> TagsInRange()
        {
            int n = instance == null ? 0 : (int)instance.numTags.Value;
            for (int i = 0; i < n; i++)
                if (tags[i].Hit()) yield return tags[i];
        }

        private static double Distance()
        {
            return instance == null ? 50 : instance.trkDist.Value;
        }

        // 距離から RSSI のおおよその値を作る（10cm で -40dBm、距離が倍で -6dB）
        public static double BaseRssi()
        {
            return -40.0 - 20.0 * Math.Log10(Distance() / 10.0);
        }

        // 遠いほど読み取りにくくする（~1.5m まではほぼ確実、4m でほぼ読めない）
        public static double ReadProbability()
        {
            double d = Distance();
            if (d <= 150) return 0.9;
            return Math.Max(0.0, 0.9 * (400 - d) / 250.0);
        }

        public static void SetLed(bool on)
        {
            if (instance == null) return;
            instance.lblLed.Text = on ? "● 読取中（LED 赤）" : "○ 待機";
            instance.lblLed.BackColor = on ? Color.FromArgb(255, 220, 220) : SystemColors.Control;
            instance.lblLed.ForeColor = on ? Color.FromArgb(200, 0, 0) : SystemColors.ControlText;
        }

        public static void SetQr(string pub, string secret)
        {
            if (instance == null) return;
            instance.txtQr.Text = pub;
            instance.txtSecret.Text = secret;
        }

        public static void SetTrigger(bool down)
        {
            TriggerDown = down;
        }
    }
}
