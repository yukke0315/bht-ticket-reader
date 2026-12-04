// PC 上で画面を確認するための RFID ダミー。DNWA.BHT1200CL.dll の代わりに使う。
// MainForm が使うメンバだけを同じ名前・型で用意している。
using System;
using System.Collections.Generic;
using System.Windows.Forms;
using RfidReader;

namespace DNWA.BHTCL
{
    public enum EN_READER_MODE { MOMENTARY, AUTO_OFF, ALTERNATE, CONTINUOUS, SOFTWARE }

    [Flags]
    public enum EN_READER_NOTIFY { NONE = 0, SOUND = 1, LED = 2 }

    public class RFID : IDisposable
    {
        public const int MAX_LEN_BUFF = 512;

        public class EnableParameter
        {
            public EN_READER_MODE ReaderMode { get; set; }
            public EN_READER_NOTIFY ReaderNotify { get; set; }
            public int UserAreaOffset { get; set; }
            public int UserAreaSize { get; set; }
        }

        public class GetDataParameter
        {
            private readonly byte[] buffer = new byte[MAX_LEN_BUFF];
            public byte[] Buffer { get { return buffer; } }
            public short RSSI { get; internal set; }
        }

        public struct DataLengthEx
        {
            public int PC;
            public int UII;
            public int ReadData;
        }

        private struct Read { public byte[] Uii; public short Rssi; }

        public event EventHandler OnDone;

        private readonly Queue<Read> buffer = new Queue<Read>();
        private readonly Timer timer = new Timer();
        private EN_READER_MODE mode;
        private bool enabled;

        public RFID()
        {
            timer.Interval = 100;
            timer.Tick += Tick;
        }

        public void Enable(EnableParameter p)
        {
            mode = p.ReaderMode;
            enabled = true;
            timer.Start();
        }

        public void Disable()
        {
            enabled = false;
            timer.Stop();
            buffer.Clear();
        }

        public void Dispose() { Disable(); timer.Dispose(); }

        public void ClearRereadData() { }

        public int GetTagNum() { return buffer.Count; }

        public DataLengthEx GetDataLengthEx()
        {
            DataLengthEx d = new DataLengthEx();
            if (buffer.Count > 0) { d.PC = 2; d.UII = buffer.Peek().Uii.Length; }
            return d;
        }

        public int GetData(GetDataParameter p)
        {
            if (buffer.Count == 0) return 0;
            Read r = buffer.Dequeue();
            p.Buffer[0] = 0x30; p.Buffer[1] = 0x00;           // PC (EPC 96bit)
            Array.Copy(r.Uii, 0, p.Buffer, 2, r.Uii.Length);
            p.RSSI = r.Rssi;
            return 2 + r.Uii.Length;
        }

        private void Tick(object sender, EventArgs e)
        {
            bool reading = enabled && (mode == EN_READER_MODE.CONTINUOUS || SimPanel.TriggerDown);
            SimPanel.SetLed(reading);
            if (!reading) return;

            int added = 0;
            foreach (SimTag t in SimPanel.TagsInRange())
            {
                buffer.Enqueue(new Read { Uii = t.Uii, Rssi = t.SampleRssi() });
                added++;
            }
            if (added > 0)
            {
                if (SimPanel.Beep) System.Media.SystemSounds.Asterisk.Play();
                if (OnDone != null) OnDone(this, EventArgs.Empty);
            }
        }
    }
}
