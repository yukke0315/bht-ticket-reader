// 端末の部品 (スキャナー、ブザー) をまとめたもの。SDK の DNWA.BHTCL を使う。
// PC のシミュレーターでは sim/FakeBht.cs が同じ名前のダミーを用意する。
using System;
using System.Windows.Forms;
using DNWA.BHTCL;

namespace TicketReader
{
    public delegate void ScanHandler(string data);

    public class Device : IDisposable
    {
        private readonly Control owner;
        private Scanner scanner;
        public event ScanHandler Scanned;
        public string OpenError;      // スキャナーを開けなかったときの説明

        public Device(Control owner)
        {
            this.owner = owner;
        }

        // トリガーを押している間だけ読む (M)。QR だけ読む (Q)。
        public void Open()
        {
            Close();
            try
            {
                scanner = new Scanner();
                scanner.OnDone += new EventHandler(OnDone);
                scanner.RdMode = "M";
                scanner.RdType = "Q";
                scanner.PortOpen = true;
                OpenError = null;
            }
            catch (Exception ex)
            {
                OpenError = ex.Message;
                Close();
            }
        }

        public void Close()
        {
            if (scanner == null) return;
            try { scanner.OnDone -= new EventHandler(OnDone); } catch { }
            try { if (scanner.PortOpen) scanner.PortOpen = false; } catch { }
            try { scanner.Dispose(); } catch { }
            scanner = null;
        }

        private void OnDone(object sender, EventArgs e)
        {
            if (owner.InvokeRequired)
            {
                owner.BeginInvoke(new EventHandler(OnDone), new object[] { sender, e });
                return;
            }
            if (scanner == null) return;
            string data;
            try { data = scanner.Input(Scanner.ALL_BUFFER); }   // 読み出さないと次を読めない
            catch (Exception) { return; }
            if (Scanned != null) Scanned(data);
        }

        // ok = 短く 1 回、それ以外 = 長めに 3 回
        public void Buzz(bool ok)
        {
            try
            {
                Beep b = new Beep();
                b.OnTime = ok ? 1 : 2;      // 100ms 単位
                b.OffTime = 1;
                b.Count = ok ? 1 : 3;
                b.Frequency = ok ? 2730 : 1000;
                b[Beep.Settings.EN_DEVICE.BUZZER] = Beep.EN_CTRL.ON;
                if (!ok) b[Beep.Settings.EN_DEVICE.VIBRATOR] = Beep.EN_CTRL.ON;
            }
            catch (Exception) { }   // 鳴らなくても受付は止めない
        }

        public void Dispose() { Close(); }
    }
}
