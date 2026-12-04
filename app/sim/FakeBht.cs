// PC のシミュレーター用: DNWA.BHT1200CL.dll の Scanner と Beep の代わり。
// Device.cs が使うメンバだけを同じ名前・型で用意している。
using System;
using System.Windows.Forms;
using TicketReader;

namespace DNWA.BHTCL
{
    public class Scanner : IDisposable
    {
        public const int ALL_BUFFER = -1;
        public event EventHandler OnDone;
        public string RdMode { get; set; }
        public string RdType { get; set; }

        private static Scanner current;
        private string data;
        private bool portOpen;

        public bool PortOpen
        {
            get { return portOpen; }
            set
            {
                if (value && SimPanel.ScannerBroken) throw new InvalidOperationException("(sim) scanner open failed");
                portOpen = value;
                data = null;
                current = value ? this : null;
            }
        }

        public string Input(int len)
        {
            if (!portOpen) throw new ObjectDisposedException("Scanner");
            string s = data ?? "";
            data = null;
            return s;
        }

        public void Dispose() { PortOpen = false; }

        // シミュレーターの「読む」ボタンやスクリプトから呼ぶ
        public static bool Inject(string text)
        {
            Scanner s = current;
            if (s == null || !s.portOpen || s.data != null) return false;   // 読み出されるまで次は読まない (実機と同じ)
            s.data = text;
            if (s.OnDone != null) s.OnDone(s, EventArgs.Empty);
            return true;
        }
    }

    public class Beep
    {
        public class Settings
        {
            public enum EN_DEVICE { BUZZER, VIBRATOR }
        }
        public enum EN_CTRL { OFF, ON }

        public int OnTime { get; set; }
        public int OffTime { get; set; }
        public int Count { get; set; }
        public int Frequency { get; set; }

        public EN_CTRL this[Settings.EN_DEVICE dev]
        {
            get { return EN_CTRL.OFF; }
            set { if (value == EN_CTRL.ON) SimPanel.Buzzed(dev.ToString(), Count, Frequency); }
        }
    }
}
