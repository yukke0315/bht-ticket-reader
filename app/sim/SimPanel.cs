// シミュレーターの操作パネル。QR の中身を選んで「読む」(= トリガー)、端末のキーを押す。
using System;
using System.Drawing;
using System.Windows.Forms;
using DNWA.BHTCL;

namespace TicketReader
{
    public class SimPanel : Form
    {
        private static SimPanel instance;
        public static bool ScannerBroken;

        private readonly MainForm device;
        private readonly ComboBox qr;
        private readonly Label buzz;

        public SimPanel(MainForm device)
        {
            instance = this;
            this.device = device;
            Text = "シミュレーター操作";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            Font = new Font("Yu Gothic UI", 9F);
            ClientSize = new Size(240, 340);

            Label l1 = new Label { Text = "QR の中身 (モックの起動時に出る RT1|… を貼る)", Location = new Point(10, 10), AutoSize = true };
            qr = new ComboBox { Location = new Point(10, 30), Width = 220 };
            qr.Items.AddRange(new object[] { "RT1|", "hello" });
            Button read = new Button { Text = "読む (トリガー)", Location = new Point(10, 60), Size = new Size(220, 40) };
            read.Click += delegate
            {
                if (!Scanner.Inject(qr.Text)) buzz.Text = "スキャナーが閉じているか、前の読み取りが未処理";
                device.Activate();
            };

            Label l2 = new Label { Text = "端末のキー", Location = new Point(10, 112), AutoSize = true };
            Controls.AddRange(new Control[] { l1, qr, read, l2 });
            string[] keys = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "BKSP", "0", "ESC", "↑", "↓", "ENT" };
            for (int i = 0; i < keys.Length; i++)
            {
                string k = keys[i];
                Button b = new Button { Text = k, Location = new Point(10 + (i % 3) * 74, 132 + (i / 3) * 34), Size = new Size(70, 30) };
                b.Click += delegate { device.SimKey(ToKey(k)); device.Activate(); };
                Controls.Add(b);
            }
            buzz = new Label { Location = new Point(10, 312), Size = new Size(220, 20) };
            Controls.Add(buzz);
        }

        public static Keys ToKey(string k)
        {
            switch (k)
            {
                case "BS":
                case "BKSP": return Keys.Back;
                case "CLR":
                case "ESC": return Keys.Escape;
                case "ENT": return Keys.Enter;
                case "↑": return Keys.Up;
                case "↑↓":
                case "↓": return Keys.Down;
            }
            return (Keys)Enum.Parse(typeof(Keys), k.Length == 1 && char.IsDigit(k[0]) ? "D" + k : k, true);
        }

        public static void Buzzed(string dev, int count, int freq)
        {
            if (instance == null) return;
            instance.buzz.Text = string.Format("{0:HH:mm:ss} {1} x{2} {3}Hz", DateTime.Now, dev, count, freq);
        }
    }
}
