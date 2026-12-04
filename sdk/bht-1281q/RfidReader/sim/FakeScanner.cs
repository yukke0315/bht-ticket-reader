// PC 上で画面を確認するためのスキャナ(QR)ダミー。DNWA.BHT1200CL.dll の Scanner の代わり。
// MainForm が使うメンバだけを同じ名前・型で用意している。
using System;
using System.Text;
using System.Windows.Forms;
using RfidReader;

namespace DNWA.BHTCL
{
    public class Scanner : IDisposable
    {
        public const int MAX_BAR_LEN = 99;
        public const int MAX_2DCODE_LEN = 8192;
        public const int ALL_BUFFER = -1;

        public event EventHandler OnDone;

        public string RdMode { get; set; }
        public string RdType { get; set; }

        private bool portOpen;
        private byte[] data;
        private int secretCount;
        private bool prevTrigger;
        private int heldTicks;
        private readonly Timer timer = new Timer();

        public Scanner()
        {
            RdMode = "FB";
            RdType = "Q:E";
            timer.Interval = 100;
            timer.Tick += Tick;
        }

        public bool PortOpen
        {
            get { return portOpen; }
            set
            {
                portOpen = value;
                data = null;
                if (value) timer.Start(); else { timer.Stop(); SimPanel.SetLed(false); }
            }
        }

        public char InBufferType { get { return data == null ? '\0' : 'Q'; } }
        public int InBufferCount { get { return data == null ? 0 : data.Length; } }
        public int LastSQRCSecretCount { get { return secretCount; } }

        public int Input(byte[] buffer, int offset, int len)
        {
            if (!portOpen) throw new ObjectDisposedException("Scanner");
            if (data == null) return 0;
            int n = Math.Min(data.Length, buffer.Length - offset);
            if (len >= 0) n = Math.Min(n, len);
            Array.Copy(data, 0, buffer, offset, n);
            data = null;
            return n;
        }

        public string Input(int len)
        {
            byte[] b = new byte[MAX_2DCODE_LEN];
            int n = Input(b, 0, len);
            return Encoding.UTF8.GetString(b, 0, n);
        }

        public void Dispose() { PortOpen = false; timer.Dispose(); }

        // 連続(C)は 1 秒ごと、それ以外はトリガを押した瞬間に 1 回読む
        private void Tick(object sender, EventArgs e)
        {
            bool cont = RdMode != null && RdMode.StartsWith("C");
            bool trig = SimPanel.TriggerDown;
            bool lit = portOpen && (cont || trig);
            SimPanel.SetLed(lit);

            bool fire = false;
            if (cont) { heldTicks++; if (heldTicks >= 10) { heldTicks = 0; fire = true; } }
            else if (trig && !prevTrigger) fire = true;
            prevTrigger = trig;

            if (!fire || data != null) return;   // 読み出されるまで次は読まない(実機と同じ)

            string pub = SimPanel.QrText;
            string sec = SimPanel.QrSecret;
            bool useSecret = !string.IsNullOrEmpty(sec) && RdType != null && RdType.Contains("Q:U");
            byte[] p = Encoding.UTF8.GetBytes(pub ?? "");
            byte[] s = useSecret ? Encoding.UTF8.GetBytes(sec) : new byte[0];
            data = new byte[p.Length + s.Length];
            Array.Copy(p, data, p.Length);
            Array.Copy(s, 0, data, p.Length, s.Length);
            secretCount = s.Length;

            if (SimPanel.Beep) System.Media.SystemSounds.Asterisk.Play();
            if (OnDone != null) OnDone(this, EventArgs.Empty);
        }
    }
}
