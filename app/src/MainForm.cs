// 整理券リーダー本体の画面。待機 -> 確認 -> 結果 (と、通信中の表示)。
//   待機: トリガーでレシートの QR (https://…/t/<publicKey>) を読む。形式が違えば通信せずに赤。
//         通ったら会場の PC の中継 (relay/relay.py) に GET /tickets/{publicKey}?booth=A で聞く。
//         中継が受付 API (robot-kiosk) の状態から券を探し、使えるか・時間枠どおりかを返す。
//   確認: 番号・ブース・時間枠と人数を出す (正しい券なら OK の音)。人数は数字キー 1 つで直す (1〜定員)。
//         ENT で POST /tickets/{publicKey}/start。warn (時間外・未呼出・不在・前の組が体験中) は黄色で、ENT をもう一度。
//   結果: 緑 = 体験開始 (少しして待機へ) / 赤 = 通せない・通信エラー。赤は ENT か ESC で消すまで次の券を読まない。
//         通信エラーは ENT で同じ人数のまま再送する
//         (中継が 30 秒以内の同じ start を ok dup=1 で返すので二重にならない)。
// スキャンはスキャナー API で受けるので、キー入力とは混ざらない。
// 画面は自分で描く (CF のコントロールでは大きな文字や色分けがしにくいため)。
using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace TicketReader
{
    public class MainForm : Form
    {
        private enum Screen { Wait, Lookup, Confirm, Starting, Result }

        private static readonly Color Navy = Color.FromArgb(0x1F, 0x2D, 0x4F);
        private static readonly Color Green = Color.FromArgb(0x2E, 0x9E, 0x4F);
        private static readonly Color Yellow = Color.FromArgb(0xF5, 0xC8, 0x1E);
        private static readonly Color Red = Color.FromArgb(0xD6, 0x3A, 0x34);
        private static readonly Color Gray = Color.FromArgb(0xDD, 0xE1, 0xE8);
        private static readonly Color Paper = Color.FromArgb(0xF3, 0xF5, 0xF9);
        private static readonly Color Pick = Color.FromArgb(0xD8, 0xEC, 0xFF);
        private static readonly Color Ink = Color.FromArgb(0x1A, 0x1A, 0x1A);
        private static readonly Color Dim = Color.FromArgb(0x55, 0x5B, 0x66);

        private readonly Config cfg;
        private readonly Device device;
        private readonly string dir;
        private readonly Timer clock = new Timer();
        private readonly Timer resultTimer = new Timer();

        private Screen screen = Screen.Wait;
        private int seq;                    // 古い応答を捨てるための要求番号
        private int deadline;               // 通信の見張り (Environment.TickCount)
        private string key = "";            // 読んだ QR の publicKey
        private ApiResult look = new ApiResult();
        private int people;                 // 人数欄
        private bool warnAck;               // warn を一度 ENT で確かめた
        private int sentPeople;
        private bool retry;                 // 結果画面で ENT = 再送
        private string lastLine = "";       // 待機画面に出す直前の結果

        private Color resColor;
        private string resTitle = "", resBig = "", resLine1 = "", resLine2 = "", resHint = "";

        private Bitmap buffer;
        private Font fHuge, fBig, fMid, fSmall;
        private int hHuge, hBig, hMid, hSmall;   // 行の高さ (CF の Font には Height が無い)

        public MainForm()
        {
            Text = "整理券リーダー";
            BackColor = Paper;
            KeyPreview = true;

            dir = ExeDir();
            cfg = Config.Load(Path.Combine(dir, "ticket.ini"));
            Log.Open(Path.Combine(dir, "ticket.log"));
            Log.Write("--- start --- server=" + cfg.Server + " booth=" + cfg.Booth + " timeout=" + cfg.TimeoutMs
                      + " reader_key=" + (cfg.ReaderKey.Length > 0 ? "set" : "MISSING"));
            foreach (string e in cfg.Errors) Log.Write("ini: " + e);

            device = new Device(this);
            device.Scanned += new ScanHandler(OnScan);

            clock.Interval = 500;
            clock.Tick += new EventHandler(OnClock);
            resultTimer.Tick += new EventHandler(OnResultTimer);
        }

        // ---- PC シミュレーター用の入口 ----
        public void SimKey(Keys k) { HandleKey(k); }
        public bool Busy { get { return screen == Screen.Lookup || screen == Screen.Starting; } }
        public string ScreenName { get { return screen.ToString(); } }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            device.Open();
            if (device.OpenError != null) Log.Write("scanner open failed: " + device.OpenError);
            clock.Enabled = true;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            clock.Enabled = false;
            resultTimer.Enabled = false;
            device.Dispose();
            Log.Write("--- exit ---");
            Log.Close();
            base.OnClosing(e);
        }

        private static string ExeDir()
        {
            string cb = Assembly.GetExecutingAssembly().GetName().CodeBase;
            if (cb.StartsWith("file:")) cb = new Uri(cb).LocalPath;   // PC は URI で返る
            return Path.GetDirectoryName(cb);
        }

        // 照会が済むまでは番号が分からないので publicKey の頭で代わりにする (ログ用)
        private string Number { get { return look.Number.Length > 0 ? look.Number : key.Length > 6 ? key.Substring(0, 6) + "…" : key; } }

        // ---- 画面遷移 ----

        private void Go(Screen s)
        {
            screen = s;
            Invalidate();
        }

        private void GoWait()
        {
            resultTimer.Enabled = false;
            retry = false;
            key = "";
            look = new ApiResult();
            Go(Screen.Wait);
        }

        private void ShowResult(Color color, string title, string big, string l1, string l2, string hint, bool autoBack)
        {
            resColor = color;
            resTitle = title; resBig = big; resLine1 = l1; resLine2 = l2; resHint = hint;
            resultTimer.Enabled = false;
            if (autoBack && cfg.ResultMs > 0)
            {
                resultTimer.Interval = cfg.ResultMs;
                resultTimer.Enabled = true;
            }
            device.Buzz(color == Green);
            Go(Screen.Result);
        }

        private void Reject(string reason, string big, string l2)
        {
            ShowResult(Red, "通せません", big, Messages.Reason(reason), l2, "ENT か ESC で戻る", false);
        }

        private void OnResultTimer(object sender, EventArgs e)
        {
            resultTimer.Enabled = false;
            if (screen == Screen.Result && !retry) GoWait();
        }

        private void OnClock(object sender, EventArgs e)
        {
            if (Busy && unchecked(Environment.TickCount - deadline) > 0)
            {
                // HttpWebRequest のタイムアウトが効かなかった場合の見張り
                seq++;
                Log.Write("watchdog timeout " + Number);
                OnReply(new HttpReply { Seq = seq, Error = "応答がありません (時間切れ)" });
                return;
            }
            Invalidate(new Rectangle(0, 0, ClientSize.Width, HeaderHeight));   // 時計
        }

        // ---- 読み取り ----

        private void OnScan(string data)
        {
            if (Busy) { Log.Write("scan ignored (busy)"); return; }
            if (screen == Screen.Result && resColor == Red)
            {
                // 赤は係員が ENT か ESC で消してから次へ (見落としたまま次の券を通さないため)
                Log.Write("scan ignored (red not acknowledged)");
                device.Buzz(false);
                return;
            }
            if (screen == Screen.Confirm) Log.Write("confirm of " + Number + " abandoned by new scan");

            string s = ReceiptQr.Clean(data);
            Log.Write("scan [" + s + "]");
            string why;
            string k = ReceiptQr.Parse(s, out why);
            if (k == null)
            {
                string hint = why == "reservation" ? "発券機で整理券に替えてもらう" : Shorten(s);
                ShowResult(Red, "読み取りエラー", "×", Messages.Reason(why), hint, "ENT か ESC で戻る", false);
                return;
            }

            // ---- 中継に聞く ----
            key = k;
            look = new ApiResult();
            retry = false;
            Send("GET", "/tickets/" + k + "?booth=" + cfg.Booth, null);
            Go(Screen.Lookup);
        }

        // ---- 通信 ----

        private void Send(string method, string path, string body)
        {
            seq++;
            deadline = unchecked(Environment.TickCount + cfg.TimeoutMs + 1500);
            Http.Send(this, seq, method, cfg.Server + path, body, cfg.ReaderKey, cfg.TimeoutMs, new HttpDone(OnReply));
        }

        private void SendStart(int n)
        {
            sentPeople = n;
            Log.Write(string.Format("start {0} people={1}", Number, n));
            Send("POST", "/tickets/" + key + "/start", string.Format("booth={0}&people={1}", cfg.Booth, n));
            Go(Screen.Starting);
        }

        private void OnReply(HttpReply r)
        {
            if (r.Seq != seq) { Log.Write("stale reply dropped"); return; }
            if (screen == Screen.Lookup) OnLookupDone(r);
            else if (screen == Screen.Starting) OnStartDone(r);
        }

        private void OnLookupDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("lookup error: " + why);
                ShowResult(Red, "通信エラー", "!", why, "もう一度読んでください", "ENT か ESC で戻る", false);
                return;
            }
            look = a;
            Log.Write(string.Format("lookup {0} [{1}] -> {2} {3} people={4}", Number, key, a.Result, a.Reason, a.People));
            if (a.Result == ResultKind.Ng)
            {
                Reject(a.Reason, a.Number.Length > 0 ? a.Number : "×", NgLine(a));
                return;
            }
            warnAck = false;
            people = a.People >= 1 ? a.People : 1;   // 受付で変えた後の人数 (サーバーの値)
            device.Buzz(a.Result == ResultKind.Ok);   // 正しい券は OK の音、warn は注意の音
            Go(Screen.Confirm);
        }

        private void OnStartDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("start error: " + why);
                retry = true;
                ShowResult(Red, "未確定 (通信エラー)", "!", why, sentPeople + "名で再送します", "ENT:再送   ESC:やめる", false);
                return;
            }
            retry = false;
            Log.Write(string.Format("start {0} -> {1} {2} people={3} dup={4}", Number, a.Result, a.Reason, a.People, a.Dup));
            if (a.Result == ResultKind.Ok)
            {
                int n = a.People >= 1 ? a.People : sentPeople;
                lastLine = string.Format("直前: {0}  {1}名 開始 {2}", Number, n, Clock.Now.ToString("HH:mm"));
                ShowResult(Green, "体験開始", Number, n + "名", "", "次の券を読んでください", true);
            }
            else
            {
                Reject(a.Reason, Number, NgLine(a));
            }
        }

        // 赤の画面の 2 行目: サーバーの文があればそれ、使用済みなら開始の時刻と人数、別ブースならどのブースか
        private static string NgLine(ApiResult a)
        {
            if (a.Message.Length > 0) return a.Message;
            if (a.Reason == "other_booth" && a.Booth.Length > 0) return "ブース " + a.Booth + " の券です";
            if (a.Reason != "used") return "";
            string t = a.StartedTime;
            if (t.Length > 0 && a.People >= 1) return string.Format("{0} に {1}名で開始済み", t, a.People);
            return t.Length > 0 ? t + " に開始済み" : "";
        }

        private static string Shorten(string s) { return s.Length > 24 ? s.Substring(0, 24) + "…" : s; }

        // ---- キー ----

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (HandleKey(e.KeyCode)) e.Handled = true;
            base.OnKeyDown(e);
        }

        private bool HandleKey(Keys k)
        {
            int kc = (int)k;
            if (kc == cfg.KeyClear || kc == cfg.KeyBack) { OnClear(); return true; }   // ESC と BKSP はどちらも「やめる・戻る」
            if (k == Keys.Enter) { OnEnter(); return true; }
            if (screen != Screen.Confirm) return false;

            // 人数は 1 桁 (1 組の上限は API の定員 capacity、今は 4)。押した数字で置き換える
            int d = Digit(k);
            if (d < 0) return false;
            if (d >= 1 && d <= MaxPeople) people = d;
            else device.Buzz(false);
            Invalidate();
            return true;
        }

        private int MaxPeople { get { return look.Capacity >= 1 && look.Capacity <= 9 ? look.Capacity : 9; } }

        private static int Digit(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return k - Keys.D0;
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return k - Keys.NumPad0;
            return -1;
        }

        private void OnEnter()
        {
            switch (screen)
            {
                case Screen.Confirm:
                    if (people < 1) { device.Buzz(false); return; }
                    if (look.Result == ResultKind.Warn && !warnAck) { warnAck = true; Invalidate(); return; }
                    SendStart(people);
                    break;
                case Screen.Result:
                    if (retry) SendStart(sentPeople);
                    else GoWait();
                    break;
            }
        }

        private void OnClear()
        {
            if (Busy)
            {
                seq++;   // 届いた応答は捨てる
                Log.Write("cancel " + Number);
                if (screen == Screen.Starting)
                    Log.Write("WARNING start of " + Number + " may or may not be recorded");
            }
            else if (screen == Screen.Result && retry)
            {
                Log.Write("WARNING start of " + Number + " left unconfirmed");
            }
            if (screen != Screen.Wait) GoWait();
        }

        // 画面の右上隅を押すと終了 (確かめてから)
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.X > ClientSize.Width - 48 && e.Y < HeaderHeight
                && MessageBox.Show("整理券リーダーを終了しますか？", "終了", MessageBoxButtons.YesNo,
                                   MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                Close();
        }

        // ---- 描画 ----

        private int HeaderHeight { get { return Math.Max(28, ClientSize.Height / 15); } }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (buffer != null) { buffer.Dispose(); buffer = null; }
            fHuge = null;
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }   // ちらつき防止 (OnPaint で全部塗る)

        protected override void OnPaint(PaintEventArgs e)
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            if (buffer == null) buffer = new Bitmap(w, h);
            using (Graphics g = Graphics.FromImage(buffer))
            {
                if (fHuge == null) MakeFonts(g, h);
                Draw(g, w, h);
            }
            e.Graphics.DrawImage(buffer, 0, 0);
        }

        // 画面の高さに合わせて文字の大きさを決める (ピクセル -> ポイント)
        private void MakeFonts(Graphics g, int h)
        {
            string name = Font.Name;
            float k = 72f / g.DpiY;
            fHuge = new Font(name, h / 9f * k, FontStyle.Bold);
            fBig = new Font(name, h / 17f * k, FontStyle.Bold);
            fMid = new Font(name, h / 26f * k, FontStyle.Bold);
            fSmall = new Font(name, h / 34f * k, FontStyle.Regular);
            hHuge = (int)g.MeasureString("A-0あ", fHuge).Height;
            hBig = (int)g.MeasureString("A-0あ", fBig).Height;
            hMid = (int)g.MeasureString("A-0あ", fMid).Height;
            hSmall = (int)g.MeasureString("A-0あ", fSmall).Height;
        }

        private void Draw(Graphics g, int w, int h)
        {
            Color bg = Paper;
            if (screen == Screen.Lookup || screen == Screen.Starting) bg = Gray;
            else if (screen == Screen.Result) bg = resColor;
            Fill(g, bg, 0, 0, w, h);
            DrawHeader(g, w);

            int top = HeaderHeight;
            int H = h - top;
            switch (screen)
            {
                case Screen.Wait:
                    Center(g, "整理券のQRを", fBig, Ink, top + H * 30 / 100, w);
                    Center(g, "読んでください", fBig, Ink, top + H * 30 / 100 + hBig + 4, w);
                    Center(g, "トリガーを押して読み取り", fSmall, Dim, top + H * 55 / 100, w);
                    if (lastLine.Length > 0) Center(g, lastLine, fMid, Dim, top + H * 66 / 100, w);
                    if (device.OpenError != null) Center(g, "スキャナーを開けません", fMid, Red, top + H * 76 / 100, w);
                    if (cfg.ReaderKey.Length == 0) Center(g, "中継の鍵 (reader_key) がありません", fSmall, Red, top + H * 82 / 100, w);
                    Center(g, cfg.Server, fSmall, Dim, h - hSmall - 6, w);
                    break;

                case Screen.Lookup:
                case Screen.Starting:
                    if (look.Number.Length > 0) Center(g, look.Number, fHuge, Ink, top + H * 25 / 100, w);
                    Center(g, screen == Screen.Lookup ? "照会中…" : "記録中…", fBig, Ink, top + H * 50 / 100, w);
                    Center(g, "ESC でやめる", fSmall, Dim, h - hSmall - 6, w);
                    break;

                case Screen.Confirm:
                    DrawConfirm(g, w, h, top);
                    break;

                case Screen.Result:
                    Center(g, resTitle, fBig, Color.White, top + H * 6 / 100, w);
                    Center(g, resBig, fHuge, Color.White, top + H * 20 / 100, w);
                    Center(g, resLine1, fBig, Color.White, top + H * 46 / 100, w);
                    Center(g, resLine2, fMid, Color.White, top + H * 60 / 100, w);
                    Center(g, resHint, fMid, Color.White, h - hMid - 10, w);
                    break;
            }
        }

        private void DrawHeader(Graphics g, int w)
        {
            int hh = HeaderHeight;
            Fill(g, Navy, 0, 0, w, hh);
            string title = cfg.Booth.Length > 0 ? "ロボット体験  ブース " + cfg.Booth : "ロボット体験";
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                SizeF ts = g.MeasureString(title, fSmall);
                g.DrawString(title, fSmall, b, 6, (hh - ts.Height) / 2);
                string now = Clock.Now.ToString("HH:mm");
                SizeF ns = g.MeasureString(now, fMid);
                g.DrawString(now, fMid, b, w - ns.Width - 8, (hh - ns.Height) / 2);
            }
        }

        private void DrawConfirm(Graphics g, int w, int h, int top)
        {
            int y = top;
            bool warn = look.Result == ResultKind.Warn;
            if (warn)
            {
                int bh = hMid * 2 + 12;
                Fill(g, Yellow, 0, y, w, bh);
                Center(g, Messages.Reason(look.Reason), fMid, Ink, y + 4, w);
                Center(g, WarnDetail(), fSmall, Ink, y + 6 + hMid, w);
                y += bh;
            }
            y += 8;
            Center(g, look.Number, fHuge, Ink, y, w);
            y += hHuge + 4;
            string where = look.Kind == "slot" && look.Slot.Length > 0
                ? "ブース " + look.Booth + "   " + look.Slot + " 枠"
                : "ブース " + look.Booth + "   順番待ち";
            Center(g, where, fMid, Ink, y, w);
            y += hMid + 2;
            string issued = "整理券の人数 " + look.People + "名";
            if (look.Children > 0) issued += " (うち子ども " + look.Children + "名)";
            Center(g, issued, fSmall, Dim, y, w);
            y += hSmall + 2;
            if (look.Current.Length > 0 && look.Reason != "busy")
            {
                Center(g, "体験中の " + look.Current + " は終了になります", fSmall, Red, y, w);
                y += hSmall;
            }
            y += 12;

            // 人数欄
            int rowH = hHuge + 16;
            int x = 24, rw = w - 48;
            Fill(g, Pick, x, y, rw, rowH);
            using (Pen p = new Pen(Navy, 3f)) g.DrawRectangle(p, new Rectangle(x, y, rw - 1, rowH - 1));
            using (SolidBrush b = new SolidBrush(Ink))
            {
                SizeF ls = g.MeasureString("人数", fMid);
                g.DrawString("人数", fMid, b, x + 12, y + (rowH - ls.Height) / 2);
                string v = people + " 名";
                SizeF vs = g.MeasureString(v, fHuge);
                g.DrawString(v, fHuge, b, x + rw - vs.Width - 14, y + (rowH - vs.Height) / 2);
            }

            int hy = h - hSmall * 2 - 10;
            if (warn && warnAck)
            {
                Fill(g, Yellow, 0, hy - 4, w, h - hy + 4);
                Center(g, "本当に通しますか？", fMid, Ink, hy - 2, w);
                Center(g, "もう一度 ENT で体験開始", fSmall, Ink, hy + hMid, w);
            }
            else
            {
                Center(g, "数字:人数を変える (1〜" + MaxPeople + "名)", fSmall, Dim, hy, w);
                Center(g, "ENT:体験開始   ESC:やめる", fSmall, Dim, hy + hSmall + 2, w);
            }
        }

        private string WarnDetail()
        {
            switch (look.Reason)
            {
                case "early":
                case "late": return look.Slot + " 枠の券 (いま " + Clock.Now.ToString("HH:mm") + ")";
                case "not_called": return "先に待っている組がいます";
                case "absent": return "通すと待ちに戻してから開始";
                case "busy": return look.Current + " を終了して開始します";
            }
            return "";
        }

        private static void Fill(Graphics g, Color c, int x, int y, int w, int h)
        {
            using (SolidBrush b = new SolidBrush(c)) g.FillRectangle(b, new Rectangle(x, y, w, h));
        }

        private static void Center(Graphics g, string s, Font f, Color c, int y, int w)
        {
            if (string.IsNullOrEmpty(s)) return;
            SizeF size = g.MeasureString(s, f);
            using (SolidBrush b = new SolidBrush(c))
                g.DrawString(s, f, b, (w - size.Width) / 2, y);
        }
    }

    // exe と同じフォルダーの ticket.log に追記する (UTF-8)。読んだ券と結果をすべて残す。
    public static class Log
    {
        private static StreamWriter w;

        public static void Open(string path)
        {
            try { w = new StreamWriter(path, true, new UTF8Encoding(false)); }
            catch (Exception) { w = null; }   // 書けなくても受付は止めない
        }

        public static void Write(string line)
        {
            if (w == null) return;
            try
            {
                w.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + line);
                w.Flush();   // 落ちても直前まで残るように
            }
            catch (Exception) { }
        }

        public static void Close()
        {
            if (w == null) return;
            try { w.Close(); } catch (Exception) { }
            w = null;
        }
    }
}
