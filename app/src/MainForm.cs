// 整理券リーダー本体の画面。待機 -> 確認 -> 結果 (と、通信中の表示)。
//   待機: トリガーでレシートの QR (https://…/t/<publicKey>) を読む。形式が違えば通信せずに赤。
//         通ったら受付 API (robot-kiosk) を直接呼んで (Direct.cs、ticket.ini に token= があるとき)、
//         または会場の PC の中継 (relay/relay.py) に GET /tickets/{publicKey}?booth=A で聞いて、
//         状態から券を探し、使えるか・時間枠どおりかを決める。
//   確認: 番号・ブース・時間枠と人数を出す (正しい券なら OK の音)。人数は数字キー 1 つで直す (1〜定員)。
//         ENT で POST /tickets/{publicKey}/start。warn (時間外・未呼出・不在・前の組が体験中) は黄色で、ENT をもう一度。
//   結果: 緑 = 体験開始 (少しして待機へ) / 赤 = 通せない・通信エラー。赤のまま次の QR を読めば、そのまま次の照会へ進む (ENT か ESC でも消せる)。
//         通信エラーは ENT で同じ人数のまま再送する
//         (30 秒以内の同じ start は ok dup=1 になるので二重にならない)。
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
    public partial class MainForm : Form
    {
        private enum Screen { Wait, Lookup, Confirm, Starting, Result, Settings, CallLoading, CallConfirm, Calling, ListLoading, List, Absent, Restoring, EndConfirm, Ending, Printing, Issue, Issuing }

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
        private int settingsPresses;        // 設定キー (F4) を続けて押した回数
        private int settingsLastTick;
        private bool exitArmed;             // 設定画面で 9 を一度押した (もう一度で終了)
        private string settingsMsg = "";
        private ApiResult list = new ApiResult();   // 待ち一覧
        private int listTop;                        // 一覧のスクロール位置 (行)
        private int listSel = -1;                   // 選んでいる行 (ListLines の番号、-1 なら無し)
        private int listRowsVisible = 8;            // 1 画面の行数 (描くときに決まる)
        private string callTargetId = "";           // 一覧で選んだ組の id (空なら次の組を呼ぶ)

        private Color resColor;
        private string resTitle = "", resBig = "", resLine1 = "", resLine2 = "";
        private ResKeys resKeys;                    // 結果画面の下のキー (何を押すとどうなるか)


        public MainForm()
        {
            Text = "整理券リーダー";
            BackColor = Paper;
            KeyPreview = true;

            dir = ExeDir();
            cfg = Config.Load(Path.Combine(dir, "ticket.ini"));
            Log.Open(Path.Combine(dir, "ticket.log"));
            Log.Write("--- start --- " + (cfg.Direct ? "api=" + cfg.Api + " (direct)" : "server=" + cfg.Server + " (relay)")
                      + " booth=" + cfg.Booth + " timeout=" + cfg.TimeoutMs
                      + (cfg.Direct ? "" : " reader_key=" + (cfg.ReaderKey.Length > 0 ? "set" : "MISSING")));
            foreach (string e in cfg.Errors) Log.Write("ini: " + e);

            device = new Device(this);
            device.Scanned += new ScanHandler(OnScan);

            clock.Interval = 500;
            clock.Tick += new EventHandler(OnClock);
            resultTimer.Tick += new EventHandler(OnResultTimer);
        }

        // ---- PC シミュレーター用の入口 ----
        public void SimKey(Keys k) { HandleKey(k); }
        public bool Busy { get { return screen == Screen.Lookup || screen == Screen.Starting || screen == Screen.CallLoading || screen == Screen.Calling || screen == Screen.ListLoading || screen == Screen.Restoring || screen == Screen.Ending || screen == Screen.Printing || screen == Screen.Issuing; } }
        public string ScreenName { get { return screen.ToString(); } }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            OpenScanner();
            PollBattery();
            clock.Enabled = true;
        }

        // スキャナーを開く。DENSO の kbifCE.exe (読んだ内容をキー入力に流す常駐ツール) が先に開いていたら止めて開き直す。
        // 起動直後でまだ開けないときは、時計のたびに開き直す (OnClock)
        private int scannerTries;
        private int scannerWait;
        private int frontTicks;             // 起動してからの時計の回数 (手前に戻すのは最初の 60 秒だけ)

        private void OpenScanner()
        {
            device.Open();
            if (device.OpenError == null) { if (scannerTries > 0) Log.Write("scanner opened"); scannerTries = 0; return; }
            scannerTries++;
            if (device.OpenError.IndexOf("already opened") >= 0)
            {
                int n = Native.Kill("kbifCE.exe");
                if (n > 0)
                {
                    Log.Write("scanner was in use; stopped kbifCE.exe");
                    System.Threading.Thread.Sleep(300);
                    device.Open();
                    if (device.OpenError == null) { Log.Write("scanner opened"); scannerTries = 0; return; }
                }
            }
            if (scannerTries == 1 || scannerTries % 20 == 0) Log.Write("scanner open failed: " + device.OpenError);
            Invalidate();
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

        private void ShowResult(Color color, string title, string big, string l1, string l2, ResKeys keys, bool autoBack)
        {
            resColor = color;
            resTitle = title; resBig = big; resLine1 = l1; resLine2 = l2; resKeys = keys;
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
            ShowResult(Red, "通せません", big, Messages.Reason(reason), l2, ResKeys.Next, false);
        }

        private void OnResultTimer(object sender, EventArgs e)
        {
            resultTimer.Enabled = false;
            if (screen == Screen.Result && !retry) GoWait();
        }

        private void OnClock(object sender, EventArgs e)
        {
            // 起動して 60 秒の間は、ほかのアプリ (自動起動の BHTAgent の画面など) が手前に出たら前に戻る
            if (frontTicks < 120 && screen != Screen.Settings)
            {
                frontTicks++;
                if (Native.ToFront(Handle)) { Log.Write("brought to front"); Taskbar.Hide(); }
            }
            // スキャナーが開けていなければ 3 秒ごとに開き直す (時計は 0.5 秒ごと)
            if (device.OpenError != null && !Busy && ++scannerWait >= 6) { scannerWait = 0; OpenScanner(); }
            if (screen == Screen.Printing && !printInFlight) PrintTick();
            if (Busy && (screen != Screen.Printing || printInFlight) && unchecked(Environment.TickCount - deadline) > 0)
            {
                // HttpWebRequest のタイムアウトが効かなかった場合の見張り
                seq++;
                Log.Write("watchdog timeout " + Number);
                OnReply(new HttpReply { Seq = seq, Error = "応答がありません (時間切れ)" });
                return;
            }
            PollBattery();
            if (cfg.Direct && !Busy) Kiosk.Prefetch(cfg.Api);   // 名前を裏で引いておく (5 分ごと。受付を待たせない)
            if (Busy) Invalidate();   // 通信中の点を動かす
            else Invalidate(new Rectangle(0, 0, ClientSize.Width, HeaderHeight));   // 時計
        }

        // ---- 読み取り ----

        private void OnScan(string data)
        {
            if (screen == Screen.Settings) { Log.Write("scan ignored (settings)"); return; }
            device.ReadBeep(cfg.ReadBeepHz);   // 読めたことをすぐ知らせる (受け付けるかどうかは後の音で分かる)
            if (Busy) { Log.Write("scan ignored (busy)"); return; }
            if (screen == Screen.Result && resColor == Red)
            {
                // 赤のまま次を読んだら、赤を消して新しい券を照会する (ENT や ESC を押さなくてよい)
                Log.Write("red dismissed by new scan" + (retry ? " (start retry abandoned " + Number + ")" : ""));
                retry = false;
            }
            if (screen == Screen.Confirm) Log.Write("confirm of " + Number + " abandoned by new scan");

            string s = ReceiptQr.Clean(data);
            Log.Write("scan [" + s + "]");
            string why;
            string k = ReceiptQr.Parse(s, out why);
            if (k == null)
            {
                string hint = why == "reservation" ? "発券機で整理券に替えてもらう" : Shorten(s);
                ShowResult(Red, "読み取りエラー", "×", Messages.Reason(why), hint, ResKeys.Next, false);
                return;
            }

            // ---- 中継に聞く ----
            key = k;
            look = new ApiResult();
            retry = false;
            if (cfg.Direct) SendDirect("lookup", 0);
            else Send("GET", "/tickets/" + k + "?booth=" + cfg.Booth, null);
            Go(Screen.Lookup);
        }

        // ---- 通信 ----

        private void Send(string method, string path, string body)
        {
            seq++;
            deadline = unchecked(Environment.TickCount + cfg.TimeoutMs + 1500);
            Http.Send(this, seq, method, cfg.Server + path, body, cfg.ReaderKey, cfg.TimeoutMs, new HttpDone(OnReply));
        }

        // 中継を通さず受付 API を直接呼ぶ (ticket.ini に token= があるとき)。応答は中継と同じ形
        private void SendDirect(string op, int n) { SendDirect(op, n, 0); }

        private void SendDirect(string op, int n, int laneNo)
        {
            seq++;
            deadline = unchecked(Environment.TickCount + cfg.TimeoutMs + 1500);
            Direct.Send(this, seq, cfg, op, key, n, laneNo, new HttpDone(OnReply));
        }

        private void SendStart(int n) { SendStart(n, lane); }

        private void SendStart(int n, int laneNo)
        {
            sentPeople = n;
            sentLane = laneNo;
            Log.Write(string.Format("start {0} people={1}", Number, n) + (laneNo > 0 ? " lane=" + laneNo : ""));
            if (cfg.Direct) SendDirect("start", n, laneNo);
            else Send("POST", "/tickets/" + key + "/start", string.Format("booth={0}&people={1}", cfg.Booth, n));
            Go(Screen.Starting);
        }

        private void OnReply(HttpReply r)
        {
            if (r.Seq != seq) { Log.Write("stale reply dropped"); return; }
            if (screen == Screen.Lookup) OnLookupDone(r);
            else if (screen == Screen.Starting) OnStartDone(r);
            else if (screen == Screen.CallLoading) OnCallInfoDone(r);
            else if (screen == Screen.Calling) OnCallDone(r);
            else if (screen == Screen.ListLoading) OnListDone(r);
            else if (screen == Screen.Restoring) OnRestoreDone(r);
            else if (screen == Screen.Ending) OnEndDone(r);
            else if (screen == Screen.Printing) OnPrintDone(r);
            else if (screen == Screen.Issuing) OnIssueDone(r);
        }

        // ---- 待ち一覧 (待機画面で 1) ----
        // ブースの体験中・待ち (API の順)・不在を出す。1 で取り直し、ENT で呼び出しへ、↑↓ か 2・8 でスクロール。

        private void StartList()
        {
            if (!cfg.Direct)
            {
                ShowResult(Red, "待ち一覧", "!", "中継では見られません", "ticket.ini に token= が要ります", ResKeys.Back, false);
                return;
            }
            key = "";
            look = new ApiResult();
            SendDirect("list", 0);
            Go(Screen.ListLoading);
        }

        private void OnListDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result != ResultKind.Ok)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("list error: " + why);
                ShowResult(Red, "通信エラー", "!", why, "", ResKeys.Back, false);
                return;
            }
            list = a;
            listTop = 0;
            listSel = FirstOf("w");   // 最初は待ちの先頭 (いちばん多い「呼ぶ」に合わせる)
            if (listSel < 0) listSel = FirstSelectable(0, 1);
            Log.Write(string.Format("list booth={0} waiting={1} absent={2}", cfg.Booth, a.Rows.Count, a.Absent.Count));
            Go(Screen.List);
        }

        // 端末の F9〜F12 は 左・下・上・右
        private static Keys Arrow(Keys k)
        {
            switch (k)
            {
                case Keys.F9: return Keys.Left;
                case Keys.F10: return Keys.Down;
                case Keys.F11: return Keys.Up;
                case Keys.F12: return Keys.Right;
            }
            return k;
        }

        // 上下 (F11・F10、2・8) で 1 行、左右 (F9・F12) で 1 画面。見出しの行は飛ばす
        private bool ListKey(Keys k)
        {
            int d = Digit(k);
            k = Arrow(k);
            if (d == 1) { StartList(); return true; }
            int step;
            if (k == Keys.Down || d == 8) step = 1;
            else if (k == Keys.Up || d == 2) step = -1;
            else if (k == Keys.Right) step = listRowsVisible;
            else if (k == Keys.Left) step = -listRowsVisible;
            else return false;
            int n = ListLines().Count;
            if (listSel < 0) { listSel = FirstSelectable(0, 1); Invalidate(); return true; }
            int target = Math.Max(0, Math.Min(n - 1, listSel + step));
            int sel = FirstSelectable(target, step > 0 ? 1 : -1);
            if (sel < 0) sel = FirstSelectable(target, step > 0 ? -1 : 1);
            if (sel >= 0) listSel = sel;
            if (listSel < listTop) listTop = listSel > 0 && ListLines()[listSel - 1][0] == "h" ? listSel - 1 : listSel;
            if (listSel >= listTop + listRowsVisible) listTop = listSel - listRowsVisible + 1;
            Invalidate();
            return true;
        }

        // from から dir の向きに、選べる行 (待ち・不在) を探す。無ければ -1
        private int FirstSelectable(int from, int dir)
        {
            System.Collections.Generic.List<string[]> lines = ListLines();
            for (int i = from; i >= 0 && i < lines.Count; i += dir)
                if (lines[i][0] != "h") return i;
            return -1;
        }

        // 一覧で選んだ組の呼び出し画面へ (もう一度 ENT で呼び出す)
        private void CallSelected()
        {
            System.Collections.Generic.List<string[]> lines = ListLines();
            if (listSel < 0 || listSel >= lines.Count || lines[listSel][0] == "h") { StartCall(); return; }
            if (lines[listSel][0] == "r") { SelectEnd(lines[listSel][3].Split('|')); return; }
            string[] r = lines[listSel][3] == null ? null : lines[listSel][3].Split('|');
            if (r == null || r.Length < 6) { StartCall(); return; }
            key = "";
            look = new ApiResult();
            look.Result = ResultKind.Ok;
            look.Number = r[0];
            look.Kind = r[1];
            look.Slot = r[2];
            look.People = TicketReader.Text.ToCount(r[3]);
            look.Status = r[4];
            look.Booth = cfg.Booth;
            look.Waiting = list.Rows.Count;
            look.Running = list.Running;
            look.Lanes = list.Lanes;
            callTargetId = r[5];
            printTargetId = r[5];
            if (look.Status == "absent")
            {
                absentFromScan = false;
                // 不在の組は「すぐ呼ぶ・待ちの先頭へ・待ちの最後へ」を選ぶ画面へ
                absentAt = r.Length > 6 ? r[6] : "";
                Log.Write("absent select " + look.Number + " id=" + callTargetId);
                Go(Screen.Absent);
                return;
            }
            Log.Write("call select " + look.Number + " id=" + callTargetId);
            Go(Screen.CallConfirm);
        }

        // 画面に出す行。種類 h = 見出し、r = 体験中、w = 待ち、a = 不在
        private System.Collections.Generic.List<string[]> ListLines()
        {
            System.Collections.Generic.List<string[]> lines = new System.Collections.Generic.List<string[]>();
            if (list.Runs.Count > 0)
            {
                lines.Add(new string[] { "h", "体験中" + (list.Lanes > 1 ? " " + list.Runs.Count + "/" + list.Lanes + "台" : ""), "", null });
                foreach (string[] r in list.Runs) lines.Add(new string[] { "r", "", "running", string.Join("|", r) });
                lines.Add(new string[] { "h", "待ち " + list.Rows.Count + " 組", "", null });
            }
            if (list.Rows.Count == 0) lines.Add(new string[] { "h", "待っている組はいません", "", null });
            foreach (string[] r in list.Rows) lines.Add(new string[] { "w", RowText(r), r.Length > 4 ? r[4] : "", string.Join("|", r) });
            if (list.Absent.Count > 0)
            {
                lines.Add(new string[] { "h", "不在 " + list.Absent.Count + " 組", "", null });
                foreach (string[] r in list.Absent) lines.Add(new string[] { "a", RowText(r), "absent", string.Join("|", r) });
            }
            return lines;
        }

        private static string RowText(string[] r)
        {
            string no = r.Length > 0 ? r[0] : "?";
            string when = r.Length > 2 && r[1] == "slot" && r[2].Length > 0 ? r[2] + "枠" : "順番待ち";
            string ppl = r.Length > 3 && r[3] != "-1" ? r[3] + "名" : "";
            return no + "  " + when + "  " + ppl;
        }

        // ---- 呼び出し (待機画面で ENT) ----
        // ブースの次の組を見せ (callinfo)、ENT で呼び出す (call)。呼び出し済みならもう一度呼ぶ (recall)。

        private void StartCall()
        {
            key = "";
            callTargetId = "";
            printTargetId = "";
            look = new ApiResult();
            if (!cfg.Direct)
            {
                ShowResult(Red, "呼び出し", "!", Messages.Reason("relay_mode"), "ticket.ini に token= が要ります", ResKeys.Back, false);
                return;
            }
            Log.Write("call info");
            SendDirect("callinfo", 0);
            Go(Screen.CallLoading);
        }

        private void OnCallInfoDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("call info error: " + why);
                ShowResult(Red, "通信エラー", "!", why, "", ResKeys.Again, false);
                return;
            }
            look = a;
            printTargetId = a.Id;
            Go(Screen.CallConfirm);
        }

        private void OnCallDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("call error: " + why);
                ShowResult(Red, "呼び出せたか不明", "!", why, "", ResKeys.Again, false);
                return;
            }
            if (a.Result == ResultKind.Ng)
            {
                Log.Write("call -> ng " + a.Reason + " " + a.Message);
                ShowResult(Red, "呼び出せません", a.Number.Length > 0 ? a.Number : "×",
                           a.Message.Length > 0 ? a.Message : Messages.Reason(a.Reason), "", ResKeys.Back, false);
                return;
            }
            Log.Write("call -> " + a.Number + (a.Dup ? " (recall)" : ""));
            lastLine = "直前: " + a.Number + " 呼出 " + Clock.Now.ToString("HH:mm");
            ShowResult(Green, a.Dup ? "もう一度呼び出しました" : "呼び出しました", a.Number, CallWhere(a),
                       a.Waiting > 1 ? "このあと 待ち " + (a.Waiting - 1) + " 組" : "", ResKeys.None, true);
        }

        // ---- 整理券を印刷させる (呼び出し画面で 0) ----
        // 受付端末 (T2s) に頼み (tickets/:id/action print)、print-jobs/:id を 1.5 秒ごとに見る。
        // ふつうは 2〜4 秒で done。受付端末が 2 分受け取らなければ API が expired にする (あとから出ることはない)。
        // ESC で見るのをやめても、頼んだ印刷は取り消されない
        private string printTargetId = "";  // 呼び出し画面に出している組の id
        private string printJob = "";       // 依頼の id (頼む前は "")
        private string printStatus = "";    // pending | printing (画面に出す)
        private bool printInFlight;         // 要求を送って応答を待っている
        private int printNextTick, printStartTick, printErrors;
        private const int PrintPollMs = 1500;
        private const int PrintGiveUpMs = 150000;   // API の expired (2 分) より少し長く待つ

        private bool CanPrint { get { return cfg.Direct && printTargetId.Length > 0 && look.Result == ResultKind.Ok; } }

        private bool printIsIssue;          // 発行してすぐの印刷 (結果の文言を変える)

        // ---- 整理券を発行する (待機画面で 0) ----
        // 整理券を持っていない人に、このブースの順番待ちの券を作り (POST /api/tickets)、受付端末で印刷させる。
        // 人数は数字キー (1〜定員)。発行できたかどうか分からないときは、二重に発行しないように自分ではやり直さない
        private int knownCapacity;          // 照会で分かった 1 枚の定員 (まだ分からなければ 0)

        private void OpenIssue()
        {
            key = "";
            look = new ApiResult();
            look.Booth = cfg.Booth;
            look.Capacity = knownCapacity;
            people = 1;
            Log.Write("issue open");
            Go(Screen.Issue);
        }

        private void StartIssue()
        {
            Log.Write("issue booth=" + cfg.Booth + " people=" + people + " requested" + (cfg.PrintTerminal.Length > 0 ? " print to " + cfg.PrintTerminal : ""));
            sentPeople = people;
            SendDirect("issue", people);
            Go(Screen.Issuing);
        }

        private void OnIssueDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("issue error: " + why);
                ShowResult(Red, "発行できたか不明", "!", "発行できたか不明", why + " (受付端末の待ちで確かめる)", ResKeys.Back, false);
                return;
            }
            if (a.Result == ResultKind.Ng)
            {
                Log.Write("issue -> ng " + a.Reason + " " + a.Message);
                ShowResult(Red, "発行できません", "×", a.Message.Length > 0 ? a.Message : Messages.Reason(a.Reason), "", ResKeys.Back, false);
                return;
            }
            look.Number = a.Number;
            printTargetId = a.Id;
            printIsIssue = true;
            lastLine = "直前: " + a.Number + "  " + a.People + "名 発行 " + Clock.Now.ToString("HH:mm");
            if (a.PrintError.Length > 0 || a.Job.Length == 0)
            {
                Log.Write("issue -> " + a.Number + " but print not requested: " + a.PrintError);
                ShowResult(Red, "発行済み・印刷できず", a.Number, "発行済み・印刷できず", a.PrintError, ResKeys.Back, false);
                return;
            }
            Log.Write("issue -> " + a.Number + " job=" + a.Job);
            printJob = a.Job;
            printStatus = a.Status;
            printErrors = 0;
            printInFlight = false;
            printStartTick = Environment.TickCount;
            printNextTick = unchecked(Environment.TickCount + PrintPollMs);
            Go(Screen.Printing);
        }

        private void StartPrint()
        {
            printIsIssue = false;
            Log.Write("print " + look.Number + " id=" + printTargetId + " requested" + (cfg.PrintTerminal.Length > 0 ? " to " + cfg.PrintTerminal : ""));
            key = printTargetId;
            printJob = "";
            printStatus = "";
            printErrors = 0;
            printStartTick = Environment.TickCount;
            printInFlight = true;
            SendDirect("print", 0);
            Go(Screen.Printing);
        }

        // 時計 (0.5 秒) から呼ぶ。次に見る時刻になったら状態を聞く
        private void PrintTick()
        {
            if (unchecked(Environment.TickCount - printStartTick) > PrintGiveUpMs)
            {
                Log.Write("print job " + printJob + " no result in " + PrintGiveUpMs / 1000 + "s");
                ShowResult(Red, "印刷できたか不明", look.Number, printIsIssue ? "発行済み・印刷は不明" : "印刷できたか不明", "受付端末から返事がありません", ResKeys.Back, false);
                return;
            }
            if (unchecked(Environment.TickCount - printNextTick) < 0) return;
            key = printJob;
            printInFlight = true;
            SendDirect("printjob", 0);
        }

        private void OnPrintDone(HttpReply r)
        {
            printInFlight = false;
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("print error: " + why);
                if (printJob.Length == 0)
                {
                    // 頼めたかどうか分からない。もう一度頼むと 2 枚出るかもしれないので、受付端末で確かめてもらう
                    ShowResult(Red, "頼めたか不明", look.Number, "印刷を頼めたか不明", why + " (受付端末で確かめる)", ResKeys.Back, false);
                    return;
                }
                if (++printErrors >= 3)
                {
                    ShowResult(Red, "印刷できたか不明", look.Number, printIsIssue ? "発行済み・印刷は不明" : "印刷できたか不明", why + " (受付端末で確かめる)", ResKeys.Back, false);
                    return;
                }
                printNextTick = unchecked(Environment.TickCount + PrintPollMs);   // 一度の通信エラーなら見続ける
                return;
            }
            if (a.Result == ResultKind.Ng)
            {
                Log.Write("print -> ng " + a.Reason + " " + a.Message);
                ShowResult(Red, "印刷できません", look.Number, a.Message.Length > 0 ? a.Message : Messages.Reason(a.Reason), "", ResKeys.Back, false);
                return;
            }
            printErrors = 0;
            if (a.Job.Length > 0) printJob = a.Job;
            if (a.Status != printStatus) Log.Write("print job " + printJob + " " + a.Status + (a.ClaimedBy.Length > 0 ? " by " + a.ClaimedBy : ""));
            printStatus = a.Status;
            if (a.Status == "done")
            {
                if (!printIsIssue) lastLine = "直前: " + look.Number + " 印刷 " + Clock.Now.ToString("HH:mm");
                ShowResult(Green, printIsIssue ? "発行しました" : "印刷しました", look.Number, a.ClaimedBy.Length > 0 ? a.ClaimedBy + " で印刷" : "", "", ResKeys.None, true);
                return;
            }
            if (a.Status == "failed")
            {
                ShowResult(Red, "印刷できませんでした", look.Number, printIsIssue ? "発行済み・印刷できず" : "印刷できませんでした",
                           a.Message.Length > 0 ? a.Message : "受付端末のプリンタを確かめてください", ResKeys.Back, false);
                return;
            }
            if (a.Status == "expired")
            {
                ShowResult(Red, "印刷されませんでした", look.Number, printIsIssue ? "発行済み・印刷されず" : "印刷されませんでした",
                           cfg.PrintTerminal.Length > 0 ? cfg.PrintTerminal + " が受け取りませんでした" : "受付端末が受け取りませんでした", ResKeys.Back, false);
                return;
            }
            printNextTick = unchecked(Environment.TickCount + PrintPollMs);   // pending・printing
            Invalidate();
        }

        // ---- 開始する台 (同時体験数が 2 以上のとき) ----
        // 最初は空いている一番若い台。全部埋まっていれば、いちばん早く始めた組 (current) の台。
        // 体験中の台を選ぶと黄色になり、その台の組を終えてから始める。
        private int lane;               // 0 = 台を選ばない (同時体験数 1・中継)
        private int sentLane;
        private string baseReason = ""; // 照会のときの注意 (台を選び直しても、時間枠・未呼出などの注意は残す)

        private bool UseLanes { get { return cfg.Direct && look.Lanes > 1; } }

        // 台ごとの体験中の番号 (いなければ "")
        private string LaneCode(int n)
        {
            foreach (string part in look.RunningLanes.Split(','))
            {
                int c = part.IndexOf(':');
                if (c > 0 && part.Substring(0, c) == n.ToString()) return part.Substring(c + 1);
            }
            return "";
        }

        private int DefaultLane()
        {
            if (!UseLanes) return 0;
            for (int i = 1; i <= look.Lanes; i++) if (LaneCode(i).Length == 0) return i;
            for (int i = 1; i <= look.Lanes; i++) if (LaneCode(i) == look.Current) return i;
            return 1;
        }

        // 選んだ台に合わせて、黄色 (その台が体験中) か白かを決め直す
        private void ApplyLane()
        {
            if (!UseLanes) { lane = 0; return; }
            if (lane < 1 || lane > look.Lanes) lane = DefaultLane();
            string occ = LaneCode(lane);
            look.Current = occ;
            if (baseReason.Length == 0 || baseReason == "busy")
            {
                look.Result = occ.Length > 0 ? ResultKind.Warn : ResultKind.Ok;
                look.Reason = occ.Length > 0 ? "busy" : "";
            }
            else
            {
                look.Result = ResultKind.Warn;
                look.Reason = baseReason;
            }
        }

        // ---- 体験を終える (待ち一覧で体験中の組を選ぶ) ----
        // 選ぶと確かめる画面へ、ENT で終える (booths/:id/action end に ticketId)。終えると取り消せないので 1 回挟む
        private int endLane;
        private string endStarted = "";

        private int FirstOf(string kind)
        {
            System.Collections.Generic.List<string[]> lines = ListLines();
            for (int i = 0; i < lines.Count; i++) if (lines[i][0] == kind) return i;
            return -1;
        }

        // r = 台, 番号, 人数, 始めた時刻, id
        private void SelectEnd(string[] r)
        {
            if (r.Length < 5) return;
            key = "";
            look = new ApiResult();
            look.Result = ResultKind.Ok;
            look.Number = r[1];
            look.People = TicketReader.Text.ToCount(r[2]);
            look.Booth = cfg.Booth;
            look.Lanes = list.Lanes;
            endLane = TicketReader.Text.ToCount(r[0]);
            endStarted = r[3];
            callTargetId = r[4];
            Log.Write("end select " + look.Number + " lane=" + endLane + " id=" + callTargetId);
            Go(Screen.EndConfirm);
        }

        private void StartEnd()
        {
            key = callTargetId;
            Log.Write("end " + look.Number + " requested");
            SendDirect("end", 0);
            Go(Screen.Ending);
        }

        private void OnEndDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("end error: " + why);
                ShowResult(Red, "終えたか不明", "!", why, "待ち一覧で確かめてください", ResKeys.Back, false);
                return;
            }
            if (a.Result == ResultKind.Ng)
            {
                Log.Write("end -> ng " + a.Reason + " " + a.Message);
                ShowResult(Red, "終えられません", look.Number, a.Message.Length > 0 ? a.Message : Messages.Reason(a.Reason), "", ResKeys.Back, false);
                return;
            }
            Log.Write("end -> " + a.Number + " lane=" + a.Lane);
            lastLine = "直前: " + a.Number + " 終了 " + Clock.Now.ToString("HH:mm");
            ShowResult(Green, "体験を終えました", a.Number, a.Lanes > 1 && a.Lane > 0 ? a.Lane + "台目が空きました" : "", "", ResKeys.None, true);
        }

        // 始めてから何分か (時刻が読めなければ -1)
        private int MinutesSince(string hm)
        {
            int c = hm.IndexOf(':');
            if (c <= 0) return -1;
            try
            {
                int start = int.Parse(hm.Substring(0, c)) * 60 + int.Parse(hm.Substring(c + 1));
                DateTime n = Clock.Now;
                int d = n.Hour * 60 + n.Minute - start;
                return d < 0 ? d + 24 * 60 : d;
            }
            catch (Exception) { return -1; }
        }

        // ---- 不在の組を戻す (待ち一覧で不在の組を選ぶ) ----
        // 1: すぐ呼ぶ (呼出表示に出す)、2: 待ちの先頭へ、3: 待ちの最後へ。restore の position = call / front / back
        private string absentAt = "";   // 不在にした時刻 (HH:mm)
        private bool absentFromScan;    // 券を読んで来た (1 は「いま開始する」)。一覧から来たときは 1 = すぐ呼ぶ

        // 不在の券を読んで「いま開始する」: 人数を確かめる画面へ。開始するときに元の順番に戻してから始める (Direct.Start)。
        // 全部の台が埋まっていれば、いつもどおり黄色の「体験中」で確かめる
        private void StartFromAbsent()
        {
            Log.Write("absent " + look.Number + " -> start now");
            warnAck = false;
            baseReason = look.Current.Length > 0 ? "busy" : "";
            if (look.Current.Length > 0) { look.Result = ResultKind.Warn; look.Reason = "busy"; }
            else { look.Result = ResultKind.Ok; look.Reason = ""; }
            ApplyLane();
            Go(Screen.Confirm);
        }

        private void StartRestore(int n)
        {
            key = callTargetId;
            Log.Write("restore " + look.Number + " " + Direct.RestorePosition(n) + " requested");
            SendDirect("restore", n);
            Go(Screen.Restoring);
        }

        private void OnRestoreDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("restore error: " + why);
                ShowResult(Red, "戻せたか不明", "!", why, "待ち一覧で確かめてください", ResKeys.Back, false);
                return;
            }
            if (a.Result == ResultKind.Ng)
            {
                Log.Write("restore -> ng " + a.Reason + " " + a.Message);
                ShowResult(Red, "戻せません", a.Number.Length > 0 ? a.Number : look.Number,
                           a.Message.Length > 0 ? a.Message : Messages.Reason(a.Reason), "", ResKeys.Back, false);
                return;
            }
            Log.Write("restore -> " + a.Number + " " + a.Position);
            string title = a.Position == "call" ? "呼び出しました" : a.Position == "front" ? "待ちの先頭に戻しました" : "待ちの最後に戻しました";
            lastLine = "直前: " + a.Number + (a.Position == "call" ? " 呼出 " : " 不在から戻す ") + Clock.Now.ToString("HH:mm");
            ShowResult(Green, title, a.Number, CallWhere(a), "", ResKeys.None, true);
        }

        private static string CallWhere(ApiResult a)
        {
            string s = a.Kind == "slot" && a.Slot.Length > 0 ? a.Slot + " 枠" : "順番待ち";
            return a.People > 0 ? s + "  " + a.People + "名" : s;
        }

        private void OnLookupDone(HttpReply r)
        {
            ApiResult a = r.Error == null ? ApiResult.Parse(r.Body) : null;
            if (a == null || a.Result == ResultKind.None)
            {
                string why = r.Error ?? "応答の形式が違います";
                Log.Write("lookup error: " + why);
                ShowResult(Red, "通信エラー", "!", why, "もう一度読んでください", ResKeys.Next, false);
                return;
            }
            look = a;
            if (a.Capacity >= 1) knownCapacity = a.Capacity;
            Log.Write(string.Format("lookup {0} [{1}] -> {2} {3} people={4}", Number, key, a.Result, a.Reason, a.People));
            if (a.Result == ResultKind.Ng)
            {
                Reject(a.Reason, a.Number.Length > 0 ? a.Number : "×", NgLine(a));
                return;
            }
            warnAck = false;
            people = a.People >= 1 ? a.People : 1;   // 受付で変えた後の人数 (サーバーの値)
            baseReason = a.Result == ResultKind.Warn ? a.Reason : "";
            lane = DefaultLane();
            ApplyLane();
            device.Buzz(a.Result == ResultKind.Ok);   // 正しい券は OK の音、warn は注意の音
            if (a.Result == ResultKind.Warn && a.Reason == "absent" && cfg.Direct && a.Id.Length > 0)
            {
                // 不在の券を読んだ: いま開始するか、待ちの先頭・最後に戻すかを選ぶ
                absentFromScan = true;
                callTargetId = a.Id;
                absentAt = a.AbsentAt;
                Go(Screen.Absent);
                return;
            }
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
                ShowResult(Red, "未確定 (通信エラー)", "!", why, sentPeople + "名で再送します", ResKeys.Retry, false);
                return;
            }
            retry = false;
            Log.Write(string.Format("start {0} -> {1} {2} people={3} dup={4}", Number, a.Result, a.Reason, a.People, a.Dup));
            if (a.Result == ResultKind.Ok)
            {
                int n = a.People >= 1 ? a.People : sentPeople;
                lastLine = string.Format("直前: {0}  {1}名 開始 {2}", Number, n, Clock.Now.ToString("HH:mm"));
                ShowResult(Green, "体験開始", Number, n + "名" + (a.Lane > 0 ? "　" + a.Lane + "台目" : ""), "", ResKeys.None, true);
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
            else Log.Write(string.Format("key 0x{0:X2} (not used)", (int)e.KeyCode));   // key_settings などを決めるとき用
            base.OnKeyDown(e);
        }

        private bool HandleKey(Keys k)
        {
            int kc = (int)k;
            if (kc == cfg.KeySettings && screen != Screen.Settings)
            {
                // 続けて 5 回 (押す間が 1.5 秒以内) で設定画面
                int now = Environment.TickCount;
                settingsPresses = settingsPresses > 0 && unchecked(now - settingsLastTick) <= 1500 ? settingsPresses + 1 : 1;
                settingsLastTick = now;
                if (settingsPresses >= 5 && !Busy) { settingsPresses = 0; OpenSettings(); }
                return true;
            }
            settingsPresses = 0;
            if (screen == Screen.Settings) return SettingsKey(k);
            // 待機画面の BKSP は「待ち一覧」 (画面の左下に出している)。ほかの画面では ESC と BKSP はどちらも「やめる・戻る」
            if (screen == Screen.Wait && kc == cfg.KeyBack && cfg.Direct) { StartList(); return true; }
            if (kc == cfg.KeyClear || kc == cfg.KeyBack) { OnClear(); return true; }
            if (k == Keys.Enter) { OnEnter(); return true; }
            if (screen == Screen.Wait && Digit(k) == 1 && cfg.Direct) { StartList(); return true; }
            if (screen == Screen.Wait && Digit(k) == 0 && cfg.Direct) { OpenIssue(); return true; }
            if (screen == Screen.Issue)
            {
                int n = Digit(k);
                if (n < 0) return false;
                if (n >= 1 && n <= MaxPeople) people = n; else device.Buzz(false);
                Invalidate();
                return true;
            }
            if (screen == Screen.List) return ListKey(k);
            if (screen == Screen.CallConfirm && Digit(k) == 0)
            {
                if (CanPrint) StartPrint(); else device.Buzz(false);
                return true;
            }
            if (screen == Screen.Absent)
            {
                int n = Digit(k);
                if (n == 1 && absentFromScan) { StartFromAbsent(); return true; }
                if (n >= 1 && n <= 3) { StartRestore(n); return true; }
                return false;
            }
            if (screen != Screen.Confirm) return false;

            // F1〜F3: 開始する台を選ぶ (同時体験数が 2 以上のブースで、直接のとき)。
            // 4 台目は画面を指で押したときだけ (F4 は設定画面のキーなので、画面の 4 台目は F5 として届ける)
            if ((k >= Keys.F1 && k <= Keys.F3) || k == Keys.F5)
            {
                int n = k == Keys.F5 ? 4 : k - Keys.F1 + 1;
                if (!UseLanes || n > look.Lanes) { device.Buzz(false); return true; }
                lane = n;
                warnAck = false;
                ApplyLane();
                Log.Write("lane " + n + " for " + Number);
                Invalidate();
                return true;
            }

            // 人数は 1 桁 (1 組の上限は API の定員 capacity、今は 4)。押した数字で置き換える
            int d = Digit(k);
            if (d < 0) return false;
            if (d >= 1 && d <= MaxPeople) people = d;
            else device.Buzz(false);
            Invalidate();
            return true;
        }

        // ---- 設定画面 (F4 を 5 回) ----
        // タスクバーを出し、今の設定と端末の様子を見せる。1: ブースを変える (ticket.ini に保存)、9 を 2 回: 終了、
        // ESC か ENT で戻る (タスクバーはまた隠す)。

        private void OpenSettings()
        {
            resultTimer.Enabled = false;
            exitArmed = false;
            settingsMsg = "";
            Log.Write("settings open");
            Taskbar.Show();
            Go(Screen.Settings);
        }

        private void CloseSettings()
        {
            Log.Write("settings close");
            Taskbar.Hide();
            BringToFront();
            GoWait();
        }

        private bool SettingsKey(Keys k)
        {
            int kc = (int)k;
            if (kc == cfg.KeyClear || kc == cfg.KeyBack || k == Keys.Enter) { CloseSettings(); return true; }
            int d = Digit(k);
            if (d == 1)
            {
                exitArmed = false;
                string list = cfg.Booths;   // ticket.ini の booths= の順 (既定 ABC)
                int bi = cfg.Booth.Length == 1 ? list.IndexOf(cfg.Booth[0]) : -1;
                string next = list[(bi + 1) % list.Length].ToString();
                try
                {
                    Config.SaveValue(Path.Combine(dir, "ticket.ini"), "booth", next);
                    cfg.Booth = next;
                    settingsMsg = "ブースを " + next + " にしました";
                    Log.Write("settings booth=" + next);
                }
                catch (Exception ex)
                {
                    settingsMsg = "保存できません: " + ex.Message;
                    Log.Write("settings save failed: " + ex.Message);
                }
            }
            else if (d == 9)
            {
                if (exitArmed) { Log.Write("settings exit"); Close(); return true; }
                exitArmed = true;
                settingsMsg = "もう一度 9 で終了します";
            }
            else return false;
            Invalidate();
            return true;
        }

        private static string DeviceIp()
        {
            try
            {
                foreach (System.Net.IPAddress a in System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName()).AddressList)
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a.ToString();
            }
            catch (Exception) { }
            return "-";
        }

        private string ExeDate()
        {
            try
            {
                string exe = Assembly.GetExecutingAssembly().GetName().CodeBase;
                if (exe.StartsWith("file:")) exe = new Uri(exe).LocalPath;
                return File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm");
            }
            catch (Exception) { return "-"; }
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
                case Screen.Wait:
                    StartCall();
                    break;
                case Screen.List:
                    CallSelected();
                    break;
                case Screen.EndConfirm:
                    StartEnd();
                    break;
                case Screen.CallConfirm:
                    if (look.Result != ResultKind.Ok) { GoWait(); break; }
                    Log.Write("call " + look.Number + " requested" + (callTargetId.Length > 0 ? " (selected)" : ""));
                    if (callTargetId.Length > 0) { key = callTargetId; SendDirect("callid", 0); }
                    else SendDirect("call", 0);
                    Go(Screen.Calling);
                    break;
                case Screen.Issue:
                    StartIssue();
                    break;
                case Screen.Confirm:
                    if (people < 1) { device.Buzz(false); return; }
                    if (look.Result == ResultKind.Warn && !warnAck) { warnAck = true; Invalidate(); return; }
                    SendStart(people);
                    break;
                case Screen.Result:
                    if (retry) SendStart(sentPeople, sentLane);
                    else if (resKeys == ResKeys.Again) StartCall();   // 呼び出しの通信エラー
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
                if (screen == Screen.Issuing)
                    Log.Write("WARNING issue may or may not be recorded");
                if (screen == Screen.Printing)
                    Log.Write("print watch left (job " + (printJob.Length > 0 ? printJob : "not yet") + ")");
            }
            else if (screen == Screen.Result && retry)
            {
                Log.Write("WARNING start of " + Number + " left unconfirmed");
            }
            if (screen != Screen.Wait) GoWait();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (listDownY < 0) return;
            int dx = e.X - listDownX, dy = e.Y - listDownY;
            int x = listDownX, y = listDownY;
            listDownX = listDownY = -1;
            if (screen != Screen.List) return;
            if (Math.Abs(dy) < U(16) && Math.Abs(dx) < U(24)) ListTap(x, y);
            else if (Math.Abs(dy) >= U(16)) ListDrag(dy);
        }

        private void ListTap(int x, int y)
        {
            int i = ListRowAt(x, y);
            if (i < 0) return;
            Log.Write("tap row " + i + (i == listSel ? " (again)" : ""));
            if (i == listSel) { HandleKey(Keys.Enter); return; }
            listSel = i;
            Invalidate();
        }

        // 指を上へずらすと先へ、下へずらすと前へ。選んでいる行は見えている範囲に残す
        private void ListDrag(int dy)
        {
            System.Collections.Generic.List<string[]> lines = ListLines();
            int step = -(int)Math.Round((double)dy / Math.Max(1, listRowPitch));
            if (step == 0) step = dy < 0 ? 1 : -1;
            int top = Math.Max(0, Math.Min(listMaxTop, listTop + step));
            Log.Write("drag list " + listTop + "->" + top);
            if (top == listTop) return;
            listTop = top;
            int last = Math.Min(lines.Count, listTop + ListRowsFrom(listTop)) - 1;
            if (listSel < listTop) { int s = FirstSelectable(listTop, 1); if (s >= 0 && s <= last) listSel = s; }
            else if (listSel > last) { int s = FirstSelectable(last, -1); if (s >= listTop) listSel = s; }
            Invalidate();
        }

        // 画面の右上隅を押すと終了 (確かめてから)
        // 下の帯の「戻る」「開始」などと設定画面の 1・9 は、指で押しても下のキーと同じ動きをする (Screens.cs の Tap)
        // 一覧の行は指でも選べる: 押した行を選び、選んでいる行をもう一度押すと ENT (呼ぶ・戻す・終了)。上下にずらすとスクロール
        private int listDownX = -1, listDownY = -1;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            listDownX = listDownY = -1;
            Keys k;
            if (TapAt(e.X, e.Y, out k))
            {
                Log.Write("tap " + k);
                HandleKey(k);
                return;
            }
            if (screen == Screen.List && listArea.Contains(e.X, e.Y))
            {
                listDownX = e.X; listDownY = e.Y;   // 離したときに、押したのか、ずらしたのかを決める
                return;
            }
            if (e.X > ClientSize.Width - 48 && e.Y < HeaderHeight
                && MessageBox.Show("整理券リーダーを終了しますか？", "終了", MessageBoxButtons.YesNo,
                                   MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                Close();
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
