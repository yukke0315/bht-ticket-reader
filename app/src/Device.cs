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

        // 読み取った瞬間の音 (一瞬だけ 1 回)。判定の音 (Buzz) とは別に、読めたことだけを知らせる。
        // hz は ticket.ini の read_beep_hz (0 なら鳴らさない)。
        // OffTime を 0 にすると鳴りっぱなしになるので 1 にし、さらに 80ms 後にこちらから止める。
        private Beep readBeep;
        private Timer readBeepStop;

        public void ReadBeep(int hz)
        {
            if (hz <= 0) return;
            try
            {
                if (readBeepStop == null)
                {
                    readBeepStop = new Timer();
                    readBeepStop.Interval = 80;
                    readBeepStop.Tick += new EventHandler(StopReadBeep);
                }
                readBeepStop.Enabled = false;
                readBeep = new Beep();
                readBeep.OnTime = 1;            // 100ms 単位 (これより短くはできないので、タイマーで切る)
                readBeep.OffTime = 1;
                readBeep.Count = 1;
                readBeep.Frequency = hz;
                readBeep[Beep.Settings.EN_DEVICE.BUZZER] = Beep.EN_CTRL.ON;
                readBeepStop.Enabled = true;
            }
            catch (Exception) { }
        }

        private void StopReadBeep(object sender, EventArgs e)
        {
            readBeepStop.Enabled = false;
            try { if (readBeep != null) readBeep[Beep.Settings.EN_DEVICE.BUZZER] = Beep.EN_CTRL.OFF; }
            catch (Exception) { }
            readBeep = null;
        }

        // ok = 短く 1 回 (高め)、それ以外 = 低めの音で短く 2 回 (ブッブッ) と振動。
        // エラーは 3 回・長めだとうるさいので、0.1 秒 x 2 回 (全部で 0.3 秒) にした。気づけるように振動は残す
        public void Buzz(bool ok)
        {
            try
            {
                Beep b = new Beep();
                b.OnTime = 1;               // 100ms 単位
                b.OffTime = 1;
                b.Count = ok ? 1 : 2;
                b.Frequency = ok ? 2730 : 880;
                b[Beep.Settings.EN_DEVICE.BUZZER] = Beep.EN_CTRL.ON;
                if (!ok) b[Beep.Settings.EN_DEVICE.VIBRATOR] = Beep.EN_CTRL.ON;
            }
            catch (Exception) { }   // 鳴らなくても受付は止めない
        }

        public void Dispose() { Close(); }
    }
}
