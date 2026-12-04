// 整理券リーダー本体の画面。
//   画面の一番下に 3 つのソフトキー (ラベルと ▼) を描く。端末の物理キー BKSP / SCAN (トリガー) / ENT の真上に来る並び。
//   待機:   トリガーでレシートの QR (https://…/t/<publicKey>) を読む。形式が違えば通信せずに赤。
//           通ったら会場の PC の中継 (relay/relay.py) に GET /tickets/{publicKey}?booth=A で聞く。
//           BKSP = 待ち一覧、ENT = 呼び出し、0 = 設定。
//   確認:   番号・時間枠と人数を出す (正しい券なら OK の音)。人数は数字キー 1 つで直す (1〜定員)。
//           ENT で POST /tickets/{publicKey}/start。warn (時間外・未呼出・不在・前の組が体験中) は黄色で、ENT は「それでも通す」。
//   結果:   緑 = 体験開始 (少しして待機へ) / 赤 = 通せない・通信エラー。赤は BKSP か ENT で待機へ戻るが、赤のままでも次の券を読める。
//           開始の通信エラーは ENT で同じ人数のまま再送する
//           (中継が 30 秒以内の同じ start を ok dup=1 で返すので二重にならない)。
//   呼び出し: 次の組 (待ちの先頭) と待ち組数・体験中の番号。ENT でその組を呼ぶ (POST /booths/A/call ticket=<id>)。
//   待ち一覧: 待ちの組を案内する順に。▲▼ で選んで ENT で呼ぶ。
//   設定:   ブース・中継・IP・端末名。1 = ブースを変える (ticket.ini に書く)、9 = アプリを終了。
// スキャンはスキャナー API で受けるので、キー入力とは混ざらない。
// 画面は自分で描く (CF のコントロールでは大きな文字や色分けがしにくいため)。
using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace TicketReader
{
    public class MainForm : Form
    {
        private enum Screen { Wait, Lookup, Confirm, Starting, Result, Fetch, Call, List, Calling, Settings }
        private enum Mark { Check, Cross, Bang }

        private static readonly Color Navy = Color.FromArgb(0x1F, 0x2D, 0x4F);
        private static readonly Color Green = Color.FromArgb(0x3E, 0x9B, 0x4F);
        private static readonly Color Yellow = Color.FromArgb(0xF0, 0xC0, 0x1C);
        private static readonly Color Red = Color.FromArgb(0xD0, 0x3B, 0x36);
        private static readonly Color Gray = Color.FromArgb(0xDD, 0xE1, 0xE8);
        private static readonly Color Paper = Color.FromArgb(0xF3, 0xF5, 0xF9);
        private static readonly Color Card = Color.White;
        private static readonly Color Pill = Color.FromArgb(0xD8, 0xEA, 0xFB);
        private static readonly Color Line = Color.FromArgb(0xD5, 0xDA, 0xE2);
        private static readonly Color Ink = Color.FromArgb(0x1A, 0x1A, 0x1A);
        private static readonly Color Dim = Color.FromArgb(0x5F, 0x66, 0x72);
        private static readonly Color DotMid = Color.FromArgb(0x80, 0x88, 0x9E);
        private static readonly Color DotLight = Color.FromArgb(0xC2, 0xC7, 0xD3);

        private readonly Config cfg;
        private readonly Device device;
        private readonly string dir;
        private readonly Timer clock = new Timer();
        private readonly Timer resultTimer = new Timer();

        private Screen screen = Screen.Wait;
        private int seq;                    // 古い応答を捨てるための要求番号
        private int deadline;               // 通信の見張り (Environment.TickCount)
        private int phase;                  // 通信中の点の動き
        private string key = "";            // 読んだ QR の publicKey
        private ApiResult look = new ApiResult();
        private int people;                 // 人数欄
        private int sentPeople;
        private bool retry;                 // 結果画面で ENT = 再送
        private string lastLine = "";       // 待機画面に出す直前の結果

        private ApiResult queue = new ApiResult();   // 呼び出し・待ち一覧の中身
        private Screen fetchFor;            // 待ち一覧を取ったあとに出す画面 (Call / List)
        private int sel, listTop;           // 待ち一覧で選んでいる行、先頭に出ている行
        private QueueItem calling;          // 呼び出し中の券
        private string hostName, hostIp;    // 設定画面に出す端末名と IP

        private Color resColor;
        private Mark resMark;
        private bool resNg;                 // 赤 (戻る / 次を読む)
        private string resTitle = "", resSub = "", resNote = "";

        private Bitmap buffer;
        private Font fGiant, fHuge, fTitle, fBig, fKey, fMid, fLabel, fSmall;
        private int hGiant, hHuge, hTitle, hBig, hKey, hMid, hSmall;   // 行の高さ (CF の Font には Height が無い)

        public MainForm()
        {
            Text = "整理券リーダー";
            BackColor = Paper;
            KeyPreview = true;

            dir = ExeDir();
            cfg = Config.Load(IniPath);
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
        public bool Busy
        {
            get { return screen == Screen.Lookup || screen == Screen.Starting || screen == Screen.Fetch || screen == Screen.Calling; }
        }
        public string ScreenName { get { return screen.ToString(); } }

        private string IniPath { get { return Path.Combine(dir, "ticket.ini"); } }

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
            calling = null;
            Go(Screen.Wait);
        }

        private void GoSettings()
        {
            if (hostName == null)
            {
                hostName = "";
                hostIp = "";
                try
                {
                    hostName = Dns.GetHostName();
                    foreach (IPAddress a in Dns.GetHostEntry(hostName).AddressList)
                        if (a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)) { hostIp = a.ToString(); break; }
                }
                catch (Exception ex) { Log.Write("host info: " + ex.Message); }
            }
            resultTimer.Enabled = false;
            Go(Screen.Settings);
        }

        private void ShowResult(Color color, Mark mark, string title, string sub, string note, bool ng, bool autoBack)
        {
            resColor = color;
            resMark = mark;
            resNg = ng;
            resTitle = title; resSub = sub; resNote = note;
            resultTimer.Enabled = false;
            if (autoBack && cfg.ResultMs > 0)
            {
                resultTimer.Interval = cfg.ResultMs;
                resultTimer.Enabled = true;
            }
            device.Buzz(!ng);
            Go(Screen.Result);
        }

        // 赤: 理由を大きく、番号と補足 (短ければ番号と同じ行) を下に
        private void Reject(string reason, string number, string detail)
        {
            string sub = number, note = detail;
            if (detail.Length > 0 && detail.Length <= 10 && number.Length > 0) { sub = number + "  " + detail; note = ""; }
            ShowResult(Red, Mark.Cross, Messages.Reason(reason), sub, note, true, false);
        }

        private void CommError(string title, string why, string note)
        {
            ShowResult(Red, Mark.Bang, title, why, note, true, false);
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
            if (Busy) { phase++; Invalidate(); return; }
            Invalidate(new Rectangle(0, 0, ClientSize.Width, HeaderHeight));   // 時計
        }

        // ---- 読み取り ----

        private void OnScan(string data)
        {
            if (Busy) { Log.Write("scan ignored (busy)"); return; }
            if (screen == Screen.Result && retry)
                Log.Write("WARNING start of " + Number + " left unconfirmed (new scan)");
            if (screen == Screen.Confirm) Log.Write("confirm of " + Number + " abandoned by new scan");

            string s = ReceiptQr.Clean(data);
            Log.Write("scan [" + s + "]");
            string why;
            string k = ReceiptQr.Parse(s, out why);
            if (k == null)
            {
                key = "";
                look = new ApiResult();
                retry = false;
                string note = why == "reservation" ? "発券機で整理券に替えてもらう" : Shorten(s);
                ShowResult(Red, Mark.Cross, Messages.Reason(why), "", note, true, false);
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
            phase = 0;
            resultTimer.Enabled = false;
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

        // 呼び出し・待ち一覧の中身を取る
        private void Fetch(Screen then)
        {
            if (cfg.Booth.Length == 0) { Reject("no_booth", "", "設定 (0 キー) で決めてください"); return; }
            fetchFor = then;
            retry = false;
            Log.Write("queue " + cfg.Booth + " for " + then);
            Send("GET", "/booths/" + cfg.Booth + "/queue", null);
            Go(Screen.Fetch);
        }

        private void SendCall(QueueItem q)
        {
            calling = q;
            Log.Write("call " + q.Code + " id=" + q.Id);
            Send("POST", "/booths/" + cfg.Booth + "/call", "ticket=" + q.Id);
            Go(Screen.Calling);
        }

        private void OnReply(HttpReply r)
        {
            if (r.Seq != seq) { Log.Write("stale reply dropped"); return; }
            if (screen == Screen.Lookup) OnLookupDone(r);
            else if (screen == Screen.Starting) OnStartDone(r);
            else if (screen == Screen.Fetch) OnFetchDone(r);
            else if (screen == Screen.Calling) OnCallDone(r);
        }

        private static ApiResult Parsed(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            return a == null || a.Result == ResultKind.None ? null : a;
        }

        private void OnLookupDone(HttpReply r)
        {
            ApiResult a = Parsed(r);
            if (a == null)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("lookup error: " + why);
                CommError("通信エラー", why, "もう一度読んでください");
                return;
            }
            look = a;
            Log.Write(string.Format("lookup {0} [{1}] -> {2} {3} people={4}", Number, key, a.Result, a.Reason, a.People));
            if (a.Result == ResultKind.Ng)
            {
                Reject(a.Reason, a.Number, NgLine(a));
                return;
            }
            people = a.People >= 1 ? a.People : 1;   // 受付で変えた後の人数 (サーバーの値)
            device.Buzz(a.Result == ResultKind.Ok);   // 正しい券は OK の音、warn は注意の音
            Go(Screen.Confirm);
        }

        private void OnStartDone(HttpReply r)
        {
            ApiResult a = Parsed(r);
            if (a == null)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("start error: " + why);
                retry = true;
                ShowResult(Red, Mark.Bang, "記録できたか不明", Number + "  " + sentPeople + "名", why, true, false);
                return;
            }
            retry = false;
            Log.Write(string.Format("start {0} -> {1} {2} people={3} dup={4}", Number, a.Result, a.Reason, a.People, a.Dup));
            if (a.Result == ResultKind.Ok)
            {
                int n = a.People >= 1 ? a.People : sentPeople;
                lastLine = string.Format("直前: {0}  {1}名 開始 {2}", Number, n, Clock.Now.ToString("HH:mm"));
                ShowResult(Green, Mark.Check, "体験開始", Number + "   " + n + "名", "", false, true);
            }
            else
            {
                Reject(a.Reason, Number, NgLine(a));
            }
        }

        private void OnFetchDone(HttpReply r)
        {
            ApiResult a = Parsed(r);
            if (a == null)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("queue error: " + why);
                CommError("通信エラー", why, "待ちの一覧を取れません");
                return;
            }
            if (a.Result != ResultKind.Ok)
            {
                Log.Write("queue -> " + a.Result + " " + a.Reason);
                Reject(a.Reason, "", a.Message);
                return;
            }
            queue = a;
            if (queue.Waiting < 0) queue.Waiting = queue.Items.Count;
            sel = 0;
            listTop = 0;
            Log.Write(string.Format("queue -> waiting={0} current={1} next={2}", queue.Waiting, queue.Current,
                                    queue.Items.Count > 0 ? queue.Items[0].Code : "-"));
            Go(fetchFor);
        }

        private void OnCallDone(HttpReply r)
        {
            ApiResult a = Parsed(r);
            string code = calling != null ? calling.Code : "";
            if (a == null)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("call error: " + why);
                CommError("呼べたか不明", why, "待ち一覧で確かめてください");
                return;
            }
            Log.Write(string.Format("call {0} -> {1} {2}", code, a.Result, a.Reason));
            if (a.Result != ResultKind.Ok)
            {
                Reject(a.Reason, code, a.Message);
                return;
            }
            string num = a.Number.Length > 0 ? a.Number : code;
            ShowResult(Navy, Mark.Check, "呼び出しました", a.People >= 1 ? num + "   " + a.People + "名" : num, "", false, true);
        }

        // 赤の画面の補足: サーバーの文があればそれ、使用済みなら入場の時刻、別ブースならどのブースか
        private static string NgLine(ApiResult a)
        {
            if (a.Message.Length > 0) return a.Message;
            if (a.Reason == "other_booth" && a.Booth.Length > 0) return "ブース " + a.Booth + " の券";
            if (a.Reason != "used") return "";
            string t = a.StartedTime;
            return t.Length > 0 ? t + " に入場" : "";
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
            if (kc == cfg.KeyClear || kc == cfg.KeyBack) { OnBack(kc == cfg.KeyBack); return true; }   // ESC と BKSP は「やめる・戻る」
            if (k == Keys.Enter) { OnEnter(); return true; }
            int d = Digit(k);
            switch (screen)
            {
                case Screen.Wait:
                    if (d != 0) return false;
                    GoSettings();
                    return true;

                case Screen.Confirm:
                    // 人数は 1 桁 (1 組の上限は API の定員 capacity、今は 4)。押した数字で置き換える
                    if (d < 0) return false;
                    if (d >= 1 && d <= MaxPeople) people = d;
                    else device.Buzz(false);
                    Invalidate();
                    return true;

                case Screen.List:
                    if (k == Keys.Up || k == Keys.Left) { MoveSel(-1); return true; }
                    if (k == Keys.Down || k == Keys.Right) { MoveSel(1); return true; }
                    return false;

                case Screen.Settings:
                    if (d == 1) { ChangeBooth(); return true; }
                    if (d == 9) { Log.Write("exit from settings"); Close(); return true; }
                    return false;
            }
            return false;
        }

        private int MaxPeople { get { return look.Capacity >= 1 && look.Capacity <= 9 ? look.Capacity : 9; } }

        private static int Digit(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return k - Keys.D0;
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return k - Keys.NumPad0;
            return -1;
        }

        private void MoveSel(int step)
        {
            int n = queue.Items.Count;
            if (n == 0) return;
            sel = Math.Max(0, Math.Min(n - 1, sel + step));
            Invalidate();
        }

        private void ChangeBooth()
        {
            string list = cfg.Booths;
            int i = cfg.Booth.Length == 1 ? list.IndexOf(cfg.Booth[0]) : -1;
            string next = list[(i + 1) % list.Length].ToString();
            if (!Config.SaveValue(IniPath, "booth", next))
            {
                Log.Write("booth change failed (ticket.ini not writable)");
                device.Buzz(false);
                return;
            }
            cfg.Booth = next;
            Log.Write("booth -> " + next);
            device.Buzz(true);
            Invalidate();
        }

        private void OnEnter()
        {
            switch (screen)
            {
                case Screen.Wait:
                    Fetch(Screen.Call);
                    break;
                case Screen.Confirm:
                    if (people < 1) { device.Buzz(false); return; }
                    SendStart(people);   // warn でも ENT 1 回 (右のソフトキーが「それでも通す」)
                    break;
                case Screen.Result:
                    if (retry) SendStart(sentPeople);
                    else GoWait();
                    break;
                case Screen.Call:
                    if (queue.Items.Count > 0) SendCall(queue.Items[0]);
                    else device.Buzz(false);
                    break;
                case Screen.List:
                    if (sel < queue.Items.Count) SendCall(queue.Items[sel]);
                    else device.Buzz(false);
                    break;
            }
        }

        private void OnBack(bool bksp)
        {
            if (screen == Screen.Wait)
            {
                if (bksp) Fetch(Screen.List);   // 待機の左のソフトキー「一覧」
                return;
            }
            if (Busy)
            {
                seq++;   // 届いた応答は捨てる
                Log.Write("cancel " + screen + " " + (calling != null ? calling.Code : Number));
                if (screen == Screen.Starting)
                    Log.Write("WARNING start of " + Number + " may or may not be recorded");
            }
            else if (screen == Screen.Result && retry)
            {
                Log.Write("WARNING start of " + Number + " left unconfirmed");
            }
            GoWait();
        }

        // 画面の右上 (時計) を押すと設定
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.X > ClientSize.Width - 80 && e.Y < HeaderHeight && !Busy) GoSettings();
        }

        // ---- 描画 ----

        private int HeaderHeight { get { return Math.Max(28, ClientSize.Height / 14); } }
        private int SoftHeight { get { return Math.Max(40, ClientSize.Height / 8); } }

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
            fGiant = new Font(name, h / 7.5f * k, FontStyle.Bold);
            fHuge = new Font(name, h / 9f * k, FontStyle.Bold);
            fTitle = new Font(name, h / 12.5f * k, FontStyle.Bold);
            fBig = new Font(name, h / 17f * k, FontStyle.Bold);
            fKey = new Font(name, h / 22f * k, FontStyle.Bold);
            fMid = new Font(name, h / 26f * k, FontStyle.Bold);
            fLabel = new Font(name, h / 26f * k, FontStyle.Regular);
            fSmall = new Font(name, h / 34f * k, FontStyle.Regular);
            hGiant = LineH(g, fGiant);
            hHuge = LineH(g, fHuge);
            hTitle = LineH(g, fTitle);
            hBig = LineH(g, fBig);
            hKey = LineH(g, fKey);
            hMid = LineH(g, fMid);
            hSmall = LineH(g, fSmall);
        }

        private static int LineH(Graphics g, Font f) { return (int)g.MeasureString("A-0あ", f).Height; }

        private void Draw(Graphics g, int w, int h)
        {
            Fill(g, screen == Screen.Result ? resColor : Paper, 0, 0, w, h);
            DrawHeader(g, w);
            int top = HeaderHeight, bot = h - SoftHeight;
            switch (screen)
            {
                case Screen.Wait: DrawWait(g, w, h, top, bot); break;
                case Screen.Lookup:
                case Screen.Starting:
                case Screen.Fetch:
                case Screen.Calling: DrawBusy(g, w, top, bot); break;
                case Screen.Confirm: DrawConfirm(g, w, h, top, bot); break;
                case Screen.Result: DrawResult(g, w, h, top, bot); break;
                case Screen.Call: DrawCall(g, w, h, top, bot); break;
                case Screen.List: DrawList(g, w, h, top, bot); break;
                case Screen.Settings: DrawSettings(g, w, h, top, bot); break;
            }
        }

        private void DrawHeader(Graphics g, int w)
        {
            int hh = HeaderHeight;
            Fill(g, Navy, 0, 0, w, hh);
            string title;
            if (screen == Screen.List) title = "待ち " + queue.Waiting + "組";
            else if (screen == Screen.Settings) title = "設定";
            else title = cfg.Booth.Length > 0 ? "ブース " + cfg.Booth : "ブース未設定";
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                SizeF ts = g.MeasureString(title, fKey);
                g.DrawString(title, fKey, b, 10, (hh - ts.Height) / 2);
                string now = Clock.Now.ToString("HH:mm");
                SizeF ns = g.MeasureString(now, fKey);
                g.DrawString(now, fKey, b, w - ns.Width - 10, (hh - ns.Height) / 2);
            }
        }

        // 一番下の 3 つのソフトキー。左 = BKSP、中 = SCAN (トリガー)、右 = ENT の真上。null なら描かない。
        // 左は灰色の札、中は札なし (文字と ▼ だけ)、右は色つきの札。改行 (\n) で 2 行にできる。
        private void SoftKeys(Graphics g, int w, int h, string left, string mid, Color midInk,
                              string right, Color rightBg, Color rightInk)
        {
            int kh = SoftHeight, slot = w / 3, pad = Math.Max(3, w / 64), y = h - kh;
            SoftKey(g, pad, y, slot - pad * 2, kh, left, Gray, Ink, true);
            SoftKey(g, slot + pad, y, slot - pad * 2, kh, mid, Color.Empty, midInk, false);
            SoftKey(g, slot * 2 + pad, y, w - slot * 2 - pad * 2, kh, right, rightBg, rightInk, true);
        }

        private void SoftKey(Graphics g, int x, int y, int kw, int kh, string label, Color bg, Color ink, bool tab)
        {
            if (label == null) return;
            if (tab) Round(g, bg, x, y, kw, kh + 16, Math.Max(6, kw / 10));   // 下の角は画面の外 (上だけ丸い札)
            string[] lines = label.Split('\n');
            Font f = fKey;
            int lh = hKey;
            if (lines.Length > 1 || g.MeasureString(label, fKey).Width > kw - 6) { f = fMid; lh = hMid; }
            int tri = Math.Max(5, kh / 9);
            int total = lh * lines.Length + tri;
            int ty = y + (kh - total) / 2;
            using (SolidBrush b = new SolidBrush(ink))
            {
                foreach (string s in lines)
                {
                    SizeF sz = g.MeasureString(s, f);
                    g.DrawString(s, f, b, x + (kw - sz.Width) / 2, ty);
                    ty += lh;
                }
                int cx = x + kw / 2;
                g.FillPolygon(b, new Point[] { new Point(cx - tri, ty), new Point(cx + tri, ty), new Point(cx, ty + tri) });
            }
        }

        private void DrawWait(Graphics g, int w, int h, int top, int bot)
        {
            int H = bot - top;
            int s = Math.Min(w, H) * 34 / 100;
            int y = top + H * 14 / 100;
            DrawQrIcon(g, (w - s) / 2, y, s);
            y += s + H * 5 / 100;
            CenterFit(g, "QRを読む", fTitle, fBig, Ink, y, w);
            y += hTitle + 8;
            if (lastLine.Length > 0) { CenterFit(g, lastLine, fMid, fSmall, Dim, y, w); y += hMid + 2; }
            if (device.OpenError != null) { Center(g, "スキャナーを開けません", fMid, Red, y, w); y += hMid + 2; }
            if (cfg.ReaderKey.Length == 0) Center(g, "中継の鍵 (reader_key) がありません", fSmall, Red, y, w);
            SoftKeys(g, w, h, "一覧", "読む", Ink, "呼出", Navy, Color.White);
        }

        // QR を読むアイコン: 四隅のかぎ括弧と、中に小さな QR
        private static void DrawQrIcon(Graphics g, int x, int y, int s)
        {
            int L = s / 4, t = Math.Max(3, s / 20);
            Fill(g, Navy, x, y, L, t); Fill(g, Navy, x, y, t, L);
            Fill(g, Navy, x + s - L, y, L, t); Fill(g, Navy, x + s - t, y, t, L);
            Fill(g, Navy, x, y + s - t, L, t); Fill(g, Navy, x, y + s - L, t, L);
            Fill(g, Navy, x + s - L, y + s - t, L, t); Fill(g, Navy, x + s - t, y + s - L, t, L);
            int m = s / 5, c = (s - m * 2) / 7, q = c * 7, ox = x + (s - q) / 2, oy = y + (s - q) / 2;
            Finder(g, ox, oy, c);
            Finder(g, ox + c * 4, oy, c);
            Finder(g, ox, oy + c * 4, c);
            int[] dots = { 4, 4, 5, 5, 6, 4, 4, 6, 6, 6, 5, 3, 3, 5 };
            for (int i = 0; i < dots.Length; i += 2)
                Fill(g, Navy, ox + dots[i] * c, oy + dots[i + 1] * c, c, c);
        }

        private static void Finder(Graphics g, int x, int y, int c)
        {
            int s = c * 3, t = Math.Max(1, c / 2);
            Fill(g, Navy, x, y, s, s);
            Fill(g, Paper, x + t, y + t, s - t * 2, s - t * 2);
            Fill(g, Navy, x + c, y + c, c, c);
        }

        private void DrawBusy(Graphics g, int w, int top, int bot)
        {
            int H = bot - top;
            int d = Math.Max(8, w / 22), gap = d * 2, cy = top + H * 36 / 100;
            Color[] cols = { Navy, DotMid, DotLight };
            for (int i = 0; i < 3; i++)
                using (SolidBrush b = new SolidBrush(cols[(i - phase % 3 + 3) % 3]))
                    g.FillEllipse(b, w / 2 + (i - 1) * gap - d / 2, cy, d, d);
            string text = screen == Screen.Lookup ? "確認中" : screen == Screen.Starting ? "記録中"
                        : screen == Screen.Calling ? "呼び出し中" : "読み込み中";
            CenterFit(g, text, fTitle, fBig, Ink, cy + d + H * 5 / 100, w);
            string sub = "";
            if (screen == Screen.Starting) sub = Number + "   " + sentPeople + "名";
            else if (screen == Screen.Calling && calling != null) sub = calling.Code;
            Center(g, sub, fBig, Dim, cy + d + H * 5 / 100 + hTitle + 6, w);
        }

        private void DrawConfirm(Graphics g, int w, int h, int top, int bot)
        {
            int y = top;
            bool warn = look.Result == ResultKind.Warn;
            if (warn)
            {
                int bh = hBig + 16;
                Fill(g, Yellow, 0, y, w, bh);
                WarnTitle(g, Messages.Reason(look.Reason), w, y + (bh - hBig) / 2);
                y += bh;
            }
            y += (bot - top) * 3 / 100;
            CenterFit(g, look.Number, fGiant, fHuge, Ink, y, w);
            y += hGiant;
            y += DrawPill(g, look.Kind == "slot" && look.Slot.Length > 0 ? look.Slot + " の枠" : "順番待ち", Pill, Navy, y, w) + 6;

            // 補足 (小さく): 注意の中身、子どもの人数、体験中の組が終わること
            if (warn) { CenterFit(g, WarnDetail(), fMid, fSmall, Ink, y, w); y += hMid; }
            string issued = "";
            if (people != look.People && look.People >= 1) issued = "整理券は " + look.People + "名";
            if (look.Children > 0) issued += (issued.Length > 0 ? "・" : "") + "うち子ども " + look.Children + "名";
            if (issued.Length > 0) { Center(g, issued, fSmall, Dim, y, w); y += hSmall; }
            if (look.Current.Length > 0 && look.Reason != "busy")
                Center(g, "体験中の " + look.Current + " は終了になります", fSmall, Red, y, w);

            // 人数欄
            int bx = w / 20, bw = w - bx * 2, bh2 = hHuge + 12, by = bot - bh2 - (bot - top) * 4 / 100;
            Round(g, Navy, bx, by, bw, bh2, 12);
            Round(g, Card, bx + 3, by + 3, bw - 6, bh2 - 6, 10);
            using (SolidBrush ink = new SolidBrush(Ink))
            using (SolidBrush dim = new SolidBrush(Dim))
            {
                int ly = by + (bh2 - hBig - hSmall) / 2;
                g.DrawString("人数", fBig, ink, bx + 16, ly);
                g.DrawString("数字キーで変更 (1〜" + MaxPeople + ")", fSmall, dim, bx + 16, ly + hBig);
                SizeF us = g.MeasureString("名", fKey);
                string n = people.ToString();
                SizeF ns = g.MeasureString(n, fHuge);
                float ux = bx + bw - 16 - us.Width;
                g.DrawString("名", fKey, ink, ux, by + bh2 - 10 - us.Height);
                g.DrawString(n, fHuge, ink, ux - ns.Width, by + (bh2 - ns.Height) / 2);
            }

            if (warn) SoftKeys(g, w, h, "やめる", null, Ink, "それでも\n通す", Yellow, Ink);
            else SoftKeys(g, w, h, "やめる", null, Ink, "開始", Green, Color.White);
        }

        // 黄色の帯: ⚠ と理由
        private void WarnTitle(Graphics g, string text, int w, int y)
        {
            Font f = g.MeasureString(text, fBig).Width + hBig + 8 > w - 12 ? fMid : fBig;
            int fh = f == fBig ? hBig : hMid;
            SizeF ts = g.MeasureString(text, f);
            int ic = fh * 3 / 4;
            int x = (int)(w - (ic + 8 + ts.Width)) / 2;
            int iy = y + (fh - ic) / 2;
            using (SolidBrush ink = new SolidBrush(Ink))
            using (SolidBrush yb = new SolidBrush(Yellow))
            {
                g.FillPolygon(ink, new Point[] { new Point(x + ic / 2, iy), new Point(x + ic, iy + ic), new Point(x, iy + ic) });
                int bw = Math.Max(2, ic / 8);
                g.FillRectangle(yb, x + ic / 2 - bw / 2, iy + ic * 3 / 8, bw, ic * 3 / 8);
                g.FillRectangle(yb, x + ic / 2 - bw / 2, iy + ic * 13 / 16, bw, bw);
                g.DrawString(text, f, ink, x + ic + 8, y);
            }
        }

        private string WarnDetail()
        {
            switch (look.Reason)
            {
                case "early":
                case "late": return "いま " + Clock.Now.ToString("HH:mm");
                case "not_called": return "先に待っている組がいます";
                case "absent": return "待ちに戻してから開始します";
                case "busy": return look.Current + " を終了して開始します";
            }
            return "";
        }

        private void DrawResult(Graphics g, int w, int h, int top, int bot)
        {
            int H = bot - top;
            int d = Math.Min(w, H) * 30 / 100;
            int cx = w / 2, cy = top + H * 8 / 100;
            using (SolidBrush wb = new SolidBrush(Color.White)) g.FillEllipse(wb, cx - d / 2, cy, d, d);
            DrawMark(g, resMark, resColor, cx - d / 2, cy, d);
            int y = cy + d + H * 5 / 100;
            CenterFit(g, resTitle, resMark == Mark.Check ? fHuge : fTitle, fBig, Color.White, y, w);
            y += (resMark == Mark.Check ? hHuge : hTitle) + 4;
            if (resSub.Length > 0) { CenterFit(g, resSub, fBig, fMid, Color.White, y, w); y += hBig + 4; }
            Wrap(g, resNote, fMid, Color.White, y, w, 2);

            if (retry) SoftKeys(g, w, h, "やめる", null, Color.White, "再送", Color.White, Red);
            else if (resNg) SoftKeys(g, w, h, "戻る", "次を読む", Color.White, null, Color.Empty, Color.Empty);
        }

        private void DrawMark(Graphics g, Mark m, Color c, int x, int y, int d)
        {
            if (m == Mark.Bang)
            {
                SizeF s = g.MeasureString("!", fHuge);
                using (SolidBrush b = new SolidBrush(c)) g.DrawString("!", fHuge, b, x + (d - s.Width) / 2, y + (d - s.Height) / 2);
                return;
            }
            int pw = Math.Max(3, d / 9);
            using (Pen p = new Pen(c, pw))
            using (SolidBrush b = new SolidBrush(c))
            {
                if (m == Mark.Check)
                {
                    Point a = P(x, y, d, 27, 52), v = P(x, y, d, 43, 68), e = P(x, y, d, 74, 36);
                    g.DrawLine(p, a.X, a.Y, v.X, v.Y);
                    g.DrawLine(p, v.X, v.Y, e.X, e.Y);
                    g.FillEllipse(b, v.X - pw / 2, v.Y - pw / 2, pw, pw);   // 折れ目のすき間を埋める
                }
                else
                {
                    Point a = P(x, y, d, 32, 32), z = P(x, y, d, 68, 68), q = P(x, y, d, 68, 32), r = P(x, y, d, 32, 68);
                    g.DrawLine(p, a.X, a.Y, z.X, z.Y);
                    g.DrawLine(p, q.X, q.Y, r.X, r.Y);
                }
            }
        }

        private static Point P(int x, int y, int d, int px, int py) { return new Point(x + d * px / 100, y + d * py / 100); }

        private void DrawCall(Graphics g, int w, int h, int top, int bot)
        {
            int H = bot - top;
            int y = top + H * 5 / 100;
            bool any = queue.Items.Count > 0;
            if (any)
            {
                QueueItem n = queue.Items[0];
                Center(g, "次の組", fKey, Dim, y, w);
                y += hKey + 2;
                CenterFit(g, n.Code, fGiant, fHuge, Ink, y, w);
                y += hGiant;
                y += DrawPill(g, n.Where + "  " + (n.People >= 1 ? n.People + "名" : ""), Pill, Navy, y, w) + 6;
                if (n.Called) Center(g, "呼び出し済み (ENT でもう一度)", fSmall, Red, y, w);
            }
            else
            {
                Center(g, "待っている組は", fBig, Dim, top + H * 22 / 100, w);
                Center(g, "いません", fBig, Dim, top + H * 22 / 100 + hBig, w);
            }

            // 待ち組数と体験中の番号
            int gap = 8, mx = w / 20, cw = (w - mx * 2 - gap) / 2, ch = hSmall + hBig + 14, cyy = bot - ch - H * 4 / 100;
            StatCard(g, mx, cyy, cw, ch, "待ち", queue.Waiting.ToString(), "組");
            StatCard(g, mx + cw + gap, cyy, cw, ch, "体験中", queue.Current.Length > 0 ? queue.Current : "なし", "");

            SoftKeys(g, w, h, "戻る", null, Ink, any ? "呼ぶ" : null, Navy, Color.White);
        }

        private void StatCard(Graphics g, int x, int y, int cw, int ch, string label, string value, string unit)
        {
            Round(g, Card, x, y, cw, ch, 10);
            using (SolidBrush dim = new SolidBrush(Dim))
            using (SolidBrush ink = new SolidBrush(Ink))
            {
                SizeF ls = g.MeasureString(label, fSmall);
                g.DrawString(label, fSmall, dim, x + (cw - ls.Width) / 2, y + 6);
                SizeF vs = g.MeasureString(value, fBig), us = g.MeasureString(unit, fSmall);
                float vx = x + (cw - vs.Width - us.Width) / 2, vy = y + 6 + hSmall;
                g.DrawString(value, fBig, ink, vx, vy);
                if (unit.Length > 0) g.DrawString(unit, fSmall, ink, vx + vs.Width, vy + hBig - hSmall - 2);
            }
        }

        private void DrawList(Graphics g, int w, int h, int top, int bot)
        {
            int mx = w / 32, y = top + 6;
            // 体験中
            SizeF cs = g.MeasureString("体験中", fSmall);
            int chipW = (int)cs.Width + 12, chipH = hSmall + 4;
            Round(g, Green, mx, y + (hKey - chipH) / 2, chipW, chipH, 5);
            using (SolidBrush wb = new SolidBrush(Color.White)) g.DrawString("体験中", fSmall, wb, mx + 6, y + (hKey - chipH) / 2 + 2);
            using (SolidBrush ib = new SolidBrush(queue.Current.Length > 0 ? Ink : Dim))
                g.DrawString(queue.Current.Length > 0 ? queue.Current : "なし", fKey, ib, mx + chipW + 6, y);
            y += hKey + 6;

            int hintY = bot - hSmall - 4;
            int rowH = hBig + 12, step = rowH + 5;
            int rows = Math.Max(1, (hintY - 4 - y + 5) / step);
            int n = queue.Items.Count;
            if (n == 0)
            {
                Center(g, "待っている組はいません", fBig, Dim, y + (hintY - y) / 3, w);
                SoftKeys(g, w, h, "戻る", null, Ink, null, Navy, Color.White);
                return;
            }
            if (sel < listTop) listTop = sel;
            if (sel >= listTop + rows) listTop = sel - rows + 1;
            for (int i = listTop; i < n && i < listTop + rows; i++)
            {
                QueueItem q = queue.Items[i];
                bool on = i == sel;
                Round(g, on ? Navy : Card, mx, y, w - mx * 2, rowH, 8);
                using (SolidBrush code = new SolidBrush(on ? Color.White : Ink))
                using (SolidBrush det = new SolidBrush(on ? Color.White : Dim))
                {
                    SizeF s = g.MeasureString(q.Code, fBig);
                    g.DrawString(q.Code, fBig, code, mx + 10, y + (rowH - s.Height) / 2);
                    SizeF ds = g.MeasureString(q.Detail, fMid);
                    g.DrawString(q.Detail, fMid, det, mx + 10 + s.Width + 10, y + (rowH - ds.Height) / 2);
                }
                if (q.Called)
                {
                    SizeF bs = g.MeasureString("呼出済", fSmall);
                    int bw = (int)bs.Width + 10, bh = hSmall + 6, bx = w - mx - bw - 8;
                    Round(g, Red, bx, y + (rowH - bh) / 2, bw, bh, 5);
                    using (SolidBrush wb = new SolidBrush(Color.White))
                        g.DrawString("呼出済", fSmall, wb, bx + 5, y + (rowH - bh) / 2 + 3);
                }
                y += step;
            }
            string hint = "▲▼ で選ぶ" + (n > rows ? "   " + (sel + 1) + " / " + n : "");
            Center(g, hint, fSmall, Dim, hintY, w);
            SoftKeys(g, w, h, "戻る", null, Ink, "呼ぶ", Navy, Color.White);
        }

        private void DrawSettings(Graphics g, int w, int h, int top, int bot)
        {
            int mx = w / 20, y = top + 6, rowH = hMid + 14;
            string server = cfg.Server.StartsWith("http://") ? cfg.Server.Substring(7) : cfg.Server;
            string[,] rows = {
                { "ブース", cfg.Booth.Length > 0 ? cfg.Booth : "未設定" },
                { "中継", server },
                { "IP", hostIp.Length > 0 ? hostIp : "不明" },
                { "端末", hostName.Length > 0 ? hostName : "不明" },
                { "中継の鍵", cfg.ReaderKey.Length > 0 ? "設定済み" : "なし" },
            };
            using (SolidBrush dim = new SolidBrush(Dim))
            using (SolidBrush ink = new SolidBrush(Ink))
            {
                for (int i = 0; i < rows.GetLength(0); i++)
                {
                    SizeF ls = g.MeasureString(rows[i, 0], fLabel);
                    g.DrawString(rows[i, 0], fLabel, dim, mx, y + (rowH - ls.Height) / 2);
                    Font vf = g.MeasureString(rows[i, 1], fMid).Width > w - mx * 2 - ls.Width - 12 ? fSmall : fMid;
                    SizeF vs = g.MeasureString(rows[i, 1], vf);
                    g.DrawString(rows[i, 1], vf, ink, w - mx - vs.Width, y + (rowH - vs.Height) / 2);
                    Fill(g, Line, mx, y + rowH - 1, w - mx * 2, 1);
                    y += rowH;
                }
            }
            int bh = hBig + 16, by2 = bot - bh - (bot - top) * 3 / 100, by1 = by2 - bh - 10;
            MenuButton(g, mx, by1, w - mx * 2, bh, "1", "ブースを変える", Navy);
            MenuButton(g, mx, by2, w - mx * 2, bh, "9", "アプリを終了", Red);
            SoftKeys(g, w, h, "戻る", null, Ink, null, Navy, Color.White);
        }

        private void MenuButton(Graphics g, int x, int y, int bw, int bh, string num, string text, Color c)
        {
            Round(g, c, x, y, bw, bh, 10);
            Round(g, Card, x + 2, y + 2, bw - 4, bh - 4, 9);
            int s = bh - 16;
            Round(g, c, x + 10, y + 8, s, s, 5);
            using (SolidBrush wb = new SolidBrush(Color.White))
            using (SolidBrush ink = new SolidBrush(Ink))
            {
                SizeF ns = g.MeasureString(num, fKey);
                g.DrawString(num, fKey, wb, x + 10 + (s - ns.Width) / 2, y + 8 + (s - ns.Height) / 2);
                SizeF ts = g.MeasureString(text, fBig);
                g.DrawString(text, fBig, ink, x + 10 + s + 12, y + (bh - ts.Height) / 2);
            }
        }

        // 角の丸い札 (中央に寄せる)。高さを返す
        private int DrawPill(Graphics g, string s, Color bg, Color ink, int y, int w)
        {
            SizeF sz = g.MeasureString(s, fKey);
            int pw = (int)sz.Width + hKey * 3 / 2, ph = hKey + 8;
            Round(g, bg, (w - pw) / 2, y, pw, ph, ph / 2);
            using (SolidBrush b = new SolidBrush(ink)) g.DrawString(s, fKey, b, (w - sz.Width) / 2, y + (ph - sz.Height) / 2);
            return ph;
        }

        // 角の丸い四角 (CF には GraphicsPath が無いので、四角 2 つと四隅の円で塗る)
        private static void Round(Graphics g, Color c, int x, int y, int w, int h, int r)
        {
            r = Math.Min(r, Math.Min(w, h) / 2);
            using (SolidBrush b = new SolidBrush(c))
            {
                if (r <= 0) { g.FillRectangle(b, x, y, w, h); return; }
                int d = r * 2;
                g.FillRectangle(b, x + r, y, w - d, h);
                g.FillRectangle(b, x, y + r, w, h - d);
                g.FillEllipse(b, x, y, d, d);
                g.FillEllipse(b, x + w - d - 1, y, d, d);
                g.FillEllipse(b, x, y + h - d - 1, d, d);
                g.FillEllipse(b, x + w - d - 1, y + h - d - 1, d, d);
            }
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

        // 幅に収まらなければ小さい字で
        private static void CenterFit(Graphics g, string s, Font f, Font small, Color c, int y, int w)
        {
            if (string.IsNullOrEmpty(s)) return;
            Center(g, s, g.MeasureString(s, f).Width > w - 12 ? small : f, c, y, w);
        }

        // 幅で折り返して最大 maxLines 行 (日本語なので 1 文字ずつ測る)
        private void Wrap(Graphics g, string s, Font f, Color c, int y, int w, int maxLines)
        {
            if (string.IsNullOrEmpty(s)) return;
            int lh = (int)g.MeasureString("あ", f).Height;
            int start = 0;
            for (int line = 0; line < maxLines && start < s.Length; line++)
            {
                int end = start + 1;
                while (end < s.Length && g.MeasureString(s.Substring(start, end - start + 1), f).Width <= w - 16) end++;
                string part = s.Substring(start, end - start);
                if (line == maxLines - 1 && end < s.Length) part = part.Substring(0, Math.Max(0, part.Length - 1)) + "…";
                Center(g, part, f, c, y, w);
                y += lh;
                start = end;
            }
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
