// 中継 (relay/relay.py) を通さず、端末から受付 API (robot-kiosk) を直接呼ぶ。
// relay.py の判定と開始の手順をそのまま移したもの。結果は中継の応答と同じ key=value の文字列にして
// HttpReply.Body に入れるので、画面側 (MainForm) は中継のときと同じに扱える。
//
// 本番は http:// でも応答する (TLS を使わない)。WinCE の TLS は本番の証明書 (ECC + SNI) に対応していないため。
// 代わりに STAFF_TOKEN が暗号化されずに流れる。ticket.ini の token= に置く。
//
//   lookup: GET /api/state から券を探す (waiting, absent, booths[].current)。無ければ GET /t/<publicKey> で
//           体験済み・取消か、無い券かを見分ける。
//   start : 人数が違えば tickets/:id/action people -> 不在なら restore
//           -> 全部の台が体験中なら booths/:id/action end (ticketId = いちばん早く始めた組)
//           -> booths/:id/action start (ticketId)。空いている台があれば誰も終えずに始める
//   同時体験数 (2026-12-04 の API 変更): booths[].lanes と running[{lane, ticket}]。無ければ 1 台・current の 1 組とみなす
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TicketReader
{
    // 本番に届かない、または応答が読めない (画面では通信エラー。開始なら ENT で再送できる)
    public class UpstreamException : Exception
    {
        public UpstreamException(string message) : base(message) { }
    }

    // 本番がエラーを返した (4xx)。Message は画面に出せる日本語
    public class ApiException : Exception
    {
        public ApiException(string message) : base(message) { }
    }

    public static class Direct
    {
        const int EarlyMin = 5;          // 枠の 5 分前から通せる
        const int DupWindowMs = 30000;   // 同じ券・同じ人数の開始がこの時間内に来たら ok dup=1

        class StartRec
        {
            public int Tick;
            public int People;
            public string Number, Booth, StartedAt;
        }

        static readonly Dictionary<string, StartRec> started = new Dictionary<string, StartRec>();
        static readonly object startLock = new object();

        // op = "lookup" か "start" か "callinfo" (ブースの次の組を見る) か "call" (次の組を呼び出す)
        public static void Send(Control owner, int seq, Config cfg, string op, string key, int people, HttpDone done)
        {
            Send(owner, seq, cfg, op, key, people, 0, done);
        }

        // lane = 開始する台 (1 から。0 なら API に任せる = 空いている一番若い台)
        public static void Send(Control owner, int seq, Config cfg, string op, string key, int people, int lane, HttpDone done)
        {
            Thread t = new Thread(delegate()
            {
                HttpReply r = new HttpReply();
                r.Seq = seq;
                try
                {
                    Kiosk k = new Kiosk(cfg.Api, cfg.Token, cfg.TimeoutMs);
                    if (op == "start") r.Body = Start(k, key, cfg.Booth, people, lane);
                    else if (op == "callinfo") r.Body = CallInfo(k, cfg.Booth);
                    else if (op == "call") r.Body = Call(k, cfg.Booth);
                    else if (op == "list") r.Body = WaitList(k, cfg.Booth);
                    else if (op == "callid") r.Body = CallId(k, cfg.Booth, key);
                    else if (op == "end") r.Body = EndId(k, cfg.Booth, key);
                    else if (op == "restore") r.Body = Restore(k, cfg.Booth, key, RestorePosition(people));
                    else if (op == "print") r.Body = Print(k, key, cfg.PrintTerminal);
                    else if (op == "issue") r.Body = Issue(k, cfg.Booth, people, cfg.PrintTerminal);
                    else if (op == "printjob") r.Body = PrintJob(k, key);
                    else r.Body = Lookup(k, key, cfg.Booth);
                }
                catch (UpstreamException ex) { r.Error = ex.Message; }
                catch (Exception ex) { r.Error = "エラー: " + ex.Message; Log.Write("direct error: " + ex); }
                try { owner.BeginInvoke(done, new object[] { r }); }
                catch (Exception) { }   // 窓が閉じた後
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---- 要求 ----

        public static string Lookup(Kiosk k, string key, string boothId)
        {
            Dictionary<string, object> st = k.State();
            Judged j = Judge(k, st, key, boothId);
            return j.Reply();
        }

        public static string Start(Kiosk k, string key, string boothId, int people)
        {
            return Start(k, key, boothId, people, 0);
        }

        // lane を指定したら、その台で始める。その台が体験中なら、その台の組を終えてから始める。
        // lane = 0 なら今までどおり (全部の台が埋まっていれば、いちばん早く始めた組を終えて、空いた台に入る)
        public static string Start(Kiosk k, string key, string boothId, int people, int lane)
        {
            lock (startLock)
            {
                StartRec rec;
                if (started.TryGetValue(key, out rec) && unchecked(Environment.TickCount - rec.Tick) < DupWindowMs
                    && rec.People == people)
                {
                    return new Kv().Add("result", "ok").Add("number", rec.Number).Add("booth", rec.Booth)
                        .Add("people", rec.People).Add("started_at", rec.StartedAt).Add("dup", 1).ToString();
                }
                Dictionary<string, object> st = k.State();
                Judged j = Judge(k, st, key, boothId);
                if (j.Result == "ng") return j.Reply();
                Dictionary<string, object> t = j.Ticket;
                int id = Json.Int(t, "id");
                string bid = boothId.Length > 0 ? boothId : Json.Str(t, "boothId");
                try
                {
                    if (people != Json.Int(t, "people"))
                        k.Post("/api/tickets/" + id + "/action", "{\"action\":\"people\",\"people\":" + people + "}");
                    if (Json.Str(t, "status") == "absent")
                        k.Post("/api/tickets/" + id + "/action", "{\"action\":\"restore\"}");
                    Dictionary<string, object> b = FindBooth(st, bid);
                    if (lane > 0)
                    {
                        if (b != null && LaneTicket(b, lane) != null)
                            k.Post("/api/booths/" + bid + "/action", "{\"action\":\"end\",\"lane\":" + lane + "}");
                        k.Post("/api/booths/" + bid + "/action", "{\"action\":\"start\",\"ticketId\":" + id + ",\"lane\":" + lane + "}");
                    }
                    else
                    {
                        Dictionary<string, object> cur = Json.Obj(b, "current");
                        if (b != null && Full(b) && cur != null)
                            k.Post("/api/booths/" + bid + "/action", "{\"action\":\"end\",\"ticketId\":" + Json.Int(cur, "id") + "}");
                        k.Post("/api/booths/" + bid + "/action", "{\"action\":\"start\",\"ticketId\":" + id + "}");
                    }
                }
                catch (ApiException ex)
                {
                    j.Result = "ng";
                    j.Reason = "server";
                    j.Fields.Add("message", ex.Message);
                    return j.Reply();
                }
                string startedAt = Clock.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                StartRec nr = new StartRec();
                nr.Tick = Environment.TickCount;
                nr.People = people;
                nr.Number = Json.Str(t, "code");
                nr.Booth = Json.Str(t, "boothId");
                nr.StartedAt = startedAt;
                started[key] = nr;
                return new Kv().Add("result", "ok").Add("number", nr.Number).Add("booth", nr.Booth).Add("people", people)
                    .Add("children", Math.Min(Math.Max(0, Json.Int(t, "children")), people)).Add("started_at", startedAt)
                    .Add("lane", lane > 0 ? lane.ToString(CultureInfo.InvariantCulture) : "").ToString();
            }
        }

        // ---- 呼び出し ----
        // ブースの「次の組」(state の booths[].next) を見せ、呼び出す。まだ呼んでいなければ tickets/:id/action call、
        // 呼び出し済みなら recall (もう一度呼ぶ)。callinfo のあとに次の組が変わっていても、call はその時点の次の組を呼ぶ。

        public static string CallInfo(Kiosk k, string boothId)
        {
            Dictionary<string, object> st = k.State();
            Dictionary<string, object> b;
            Dictionary<string, object> t;
            string ng = NextOf(st, boothId, out b, out t);
            if (ng != null) return new Kv().Add("result", "ng").Add("reason", ng).Add("booth", boothId).ToString();
            return NextKv(st, b, t).ToString();
        }

        public static string Call(Kiosk k, string boothId)
        {
            Dictionary<string, object> st = k.State();
            Dictionary<string, object> b;
            Dictionary<string, object> t;
            string ng = NextOf(st, boothId, out b, out t);
            if (ng != null) return new Kv().Add("result", "ng").Add("reason", ng).Add("booth", boothId).ToString();
            Kv f = NextKv(st, b, t);
            bool again = Json.Str(t, "status") == "called";
            try
            {
                k.Post("/api/tickets/" + Json.Int(t, "id") + "/action", again ? "{\"action\":\"recall\"}" : "{\"action\":\"call\"}");
            }
            catch (ApiException ex)
            {
                return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message)
                    .Add("number", Json.Str(t, "code")).ToString();
            }
            Log.Write("call " + Json.Str(t, "code") + (again ? " (recall)" : ""));
            return f.Add("dup", again ? 1 : 0).ToString();
        }

        // ---- 待ち一覧 ----
        // result=ok booth= current=<体験中> waiting=<組数> と、1 組ずつ
        //   row=<番号>|<slot か queue>|<枠>|<人数>|<waiting か called>|<id>      (state の waiting のうちこのブース、API の順)
        //   absent=<番号>|<slot か queue>|<枠>|<人数>|absent|<id>|<不在にした時刻 HH:mm>   (不在、最近不在にした順)
        //   run=<台>|<番号>|<人数>|<始めた時刻 HH:mm>|<id>                       (体験中、台の順)
        public static string WaitList(Kiosk k, string boothId)
        {
            Dictionary<string, object> st = k.State();
            Kv r = new Kv().Add("result", "ok").Add("booth", boothId);
            Dictionary<string, object> b = boothId.Length > 0 ? FindBooth(st, boothId) : null;
            if (b != null) r.Add("lanes", Lanes(b)).Add("running", RunningCodes(b));
            int n = 0;
            Kv rows = new Kv();
            // 体験中 run=<台>|<番号>|<人数>|<始めた時刻 HH:mm>|<id>  (台の順)
            if (b != null && b.ContainsKey("running"))
            {
                int i = 0;
                foreach (object o in Json.Arr(b, "running"))
                {
                    i++;
                    Dictionary<string, object> x = o as Dictionary<string, object>;
                    Dictionary<string, object> t = Json.Obj(x, "ticket");
                    if (t == null) continue;
                    int ln = Json.Int(x, "lane");
                    rows.Add("run", (ln > 0 ? ln : i) + "|" + Json.Str(t, "code") + "|" + Json.Int(t, "people") + "|"
                             + HourMin(JstTime(Json.Str(t, "startedAt"))) + "|" + Json.Int(t, "id"));
                }
            }
            else if (b != null && Json.Obj(b, "current") != null)
            {
                Dictionary<string, object> t = Json.Obj(b, "current");
                rows.Add("run", "1|" + Json.Str(t, "code") + "|" + Json.Int(t, "people") + "|"
                         + HourMin(JstTime(Json.Str(t, "startedAt"))) + "|" + Json.Int(t, "id"));
            }
            foreach (object o in Json.Arr(st, "waiting"))
            {
                Dictionary<string, object> t = o as Dictionary<string, object>;
                if (t == null || (boothId.Length > 0 && Json.Str(t, "boothId") != boothId)) continue;
                rows.Add("row", Row(t) + "|" + Json.Str(t, "status") + "|" + Json.Int(t, "id"));
                n++;
            }
            foreach (object o in Json.Arr(st, "absent"))
            {
                Dictionary<string, object> t = o as Dictionary<string, object>;
                if (t == null || (boothId.Length > 0 && Json.Str(t, "boothId") != boothId)) continue;
                rows.Add("absent", Row(t) + "|absent|" + Json.Int(t, "id") + "|" + AbsentAt(t));
            }
            r.Add("waiting", n);
            r.Append(rows);
            return r.ToString();
        }

        static string Row(Dictionary<string, object> t)
        {
            return Json.Str(t, "code") + "|" + Json.Str(t, "type") + "|" + Json.Str(t, "slotTime") + "|" + Json.Int(t, "people");
        }

        // 待ち一覧で選んだ組 (id) を呼び出す。呼び出し済みなら recall。一覧から外れていれば (体験中・取消など) ng gone
        public static string CallId(Kiosk k, string boothId, string idText)
        {
            int id;
            try { id = int.Parse(idText, CultureInfo.InvariantCulture); }
            catch (Exception) { return new Kv().Add("result", "ng").Add("reason", "gone").ToString(); }
            Dictionary<string, object> st = k.State();
            Dictionary<string, object> t = null;
            foreach (string list in new string[] { "waiting", "absent" })
                foreach (object o in Json.Arr(st, list))
                {
                    Dictionary<string, object> x = o as Dictionary<string, object>;
                    if (x != null && Json.Int(x, "id") == id) t = x;
                }
            if (t == null) return new Kv().Add("result", "ng").Add("reason", "gone").ToString();
            Dictionary<string, object> b = FindBooth(st, Json.Str(t, "boothId"));
            if (boothId.Length > 0 && Json.Str(t, "boothId") != boothId)
                return new Kv().Add("result", "ng").Add("reason", "other_booth").Add("number", Json.Str(t, "code")).ToString();
            Kv f = NextKv(st, b, t);
            bool again = Json.Str(t, "status") == "called";
            try
            {
                k.Post("/api/tickets/" + id + "/action", again ? "{\"action\":\"recall\"}" : "{\"action\":\"call\"}");
            }
            catch (ApiException ex)
            {
                return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message)
                    .Add("number", Json.Str(t, "code")).ToString();
            }
            Log.Write("call " + Json.Str(t, "code") + " (selected" + (again ? ", recall" : "") + ")");
            return f.Add("dup", again ? 1 : 0).ToString();
        }

        // ---- 不在の組を戻す ----
        // tickets/:id/action restore に戻し方 (position) を付ける。call = すぐ呼出、front = 待ちの先頭、back = 待ちの最後。
        // 画面の数字 1・2・3 がこの順。不在の一覧から外れていれば (もう戻した・取消など) ng gone
        public static string RestorePosition(int n)
        {
            return n == 1 ? "call" : n == 2 ? "front" : n == 3 ? "back" : "";
        }

        public static string Restore(Kiosk k, string boothId, string idText, string position)
        {
            int id;
            try { id = int.Parse(idText, CultureInfo.InvariantCulture); }
            catch (Exception) { return new Kv().Add("result", "ng").Add("reason", "gone").ToString(); }
            if (position.Length == 0) return new Kv().Add("result", "ng").Add("reason", "server").Add("message", "戻し方が正しくありません").ToString();
            Dictionary<string, object> st = k.State();
            Dictionary<string, object> t = null;
            foreach (object o in Json.Arr(st, "absent"))
            {
                Dictionary<string, object> x = o as Dictionary<string, object>;
                if (x != null && Json.Int(x, "id") == id) t = x;
            }
            if (t == null) return new Kv().Add("result", "ng").Add("reason", "gone").ToString();
            if (boothId.Length > 0 && Json.Str(t, "boothId") != boothId)
                return new Kv().Add("result", "ng").Add("reason", "other_booth").Add("number", Json.Str(t, "code")).ToString();
            Dictionary<string, object> b = FindBooth(st, Json.Str(t, "boothId"));
            try
            {
                k.Post("/api/tickets/" + id + "/action", "{\"action\":\"restore\",\"position\":\"" + position + "\"}");
            }
            catch (ApiException ex)
            {
                return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message)
                    .Add("number", Json.Str(t, "code")).ToString();
            }
            Log.Write("restore " + Json.Str(t, "code") + " " + position);
            return NextKv(st, b, t).Add("position", position).ToString();
        }

        // ---- 整理券を印刷させる (2026-12-05 の API 変更) ----
        // tickets/:id/action print で受付端末 (T2s) に頼む。受付端末が 2 秒ごとに見に来て印刷する。
        // 頼んだら print-jobs/:id を数秒おきに見て、done・failed・expired になるまで待つ (MainForm)
        public static string Print(Kiosk k, string idText, string terminal)
        {
            int id;
            try { id = int.Parse(idText, CultureInfo.InvariantCulture); }
            catch (Exception) { return new Kv().Add("result", "ng").Add("reason", "gone").ToString(); }
            string body = "{\"action\":\"print\"" + (terminal.Length > 0 ? ",\"terminal\":\"" + terminal + "\"" : "") + "}";
            string res;
            try { res = k.PostRead("/api/tickets/" + id + "/action", body); }
            catch (ApiException ex) { return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message).ToString(); }
            Dictionary<string, object> o = Json.Parse(res) as Dictionary<string, object>;
            Dictionary<string, object> job = Json.Obj(o, "printJob");
            if (job == null) throw new UpstreamException("サーバーの応答が変です");
            Log.Write("print " + Json.Str(Json.Obj(o, "ticket"), "code") + " job=" + Json.Int(job, "id") + (terminal.Length > 0 ? " terminal=" + terminal : ""));
            return JobKv(job).Add("number", Json.Str(Json.Obj(o, "ticket"), "code")).ToString();
        }

        // ---- 整理券を発行して印刷させる (待機画面で 0) ----
        // POST /api/tickets で順番待ちの券を作り (201)、続けて print を頼む。発券できたら番号は必ず返す:
        // 印刷を頼めなかったときも result=ok に print_error を付ける (券はもうあるので、発券をやり直させない)
        public static string Issue(Kiosk k, string boothId, int people, string terminal)
        {
            if (boothId.Length == 0) return new Kv().Add("result", "ng").Add("reason", "no_booth").ToString();
            string res;
            try
            {
                res = k.PostRead("/api/tickets", "{\"boothId\":\"" + boothId + "\",\"type\":\"queue\",\"people\":"
                    + people.ToString(CultureInfo.InvariantCulture) + ",\"children\":0}");
            }
            catch (ApiException ex) { return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message).ToString(); }
            Dictionary<string, object> t = Json.Obj(Json.Parse(res) as Dictionary<string, object>, "ticket");
            if (t == null) throw new UpstreamException("サーバーの応答が変です");
            int id = Json.Int(t, "id");
            Log.Write("issue " + Json.Str(t, "code") + " id=" + id + " people=" + Json.Int(t, "people"));
            Kv ok = new Kv().Add("result", "ok").Add("number", Json.Str(t, "code")).Add("id", id)
                .Add("people", Json.Int(t, "people")).Add("booth", boothId);
            string pr;
            try { pr = Print(k, id.ToString(CultureInfo.InvariantCulture), terminal); }
            catch (UpstreamException ex) { return ok.Add("print_error", ex.Message).ToString(); }
            ApiResult p = ApiResult.Parse(pr);
            if (p.Result != ResultKind.Ok) return ok.Add("print_error", p.Message.Length > 0 ? p.Message : "印刷を頼めませんでした").ToString();
            return ok.Add("job", p.Job).Add("status", p.Status).ToString();
        }

        public static string PrintJob(Kiosk k, string jobText)
        {
            int id;
            try { id = int.Parse(jobText, CultureInfo.InvariantCulture); }
            catch (Exception) { return new Kv().Add("result", "ng").Add("reason", "server").Add("message", "印刷の依頼が分かりません").ToString(); }
            string res;
            try { res = k.Get("/api/print-jobs/" + id); }
            catch (ApiException ex) { return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message).ToString(); }
            Dictionary<string, object> job = Json.Obj(Json.Parse(res) as Dictionary<string, object>, "printJob");
            if (job == null) throw new UpstreamException("サーバーの応答が変です");
            return JobKv(job).ToString();
        }

        // status = pending | printing | done | failed | expired
        static Kv JobKv(Dictionary<string, object> job)
        {
            return new Kv().Add("result", "ok").Add("job", Json.Int(job, "id")).Add("status", Json.Str(job, "status"))
                .Add("claimed_by", Json.Str(job, "claimedBy")).Add("message", Json.Str(job, "error"));
        }

        // ---- 体験を終える (待ち一覧で体験中の組を選ぶ) ----
        // booths/:id/action end に ticketId を付ける。もう体験中でなければ (ほかで終えた) ng not_running
        public static string EndId(Kiosk k, string boothId, string idText)
        {
            int id;
            try { id = int.Parse(idText, CultureInfo.InvariantCulture); }
            catch (Exception) { return new Kv().Add("result", "ng").Add("reason", "not_running").ToString(); }
            Dictionary<string, object> st = k.State();
            Dictionary<string, object> b = FindBooth(st, boothId);
            if (b == null) return new Kv().Add("result", "ng").Add("reason", "no_booth").ToString();
            Dictionary<string, object> t = null;
            int lane = 0, i = 0;
            if (b.ContainsKey("running"))
            {
                foreach (object o in Json.Arr(b, "running"))
                {
                    i++;
                    Dictionary<string, object> x = o as Dictionary<string, object>;
                    Dictionary<string, object> y = Json.Obj(x, "ticket");
                    if (y != null && Json.Int(y, "id") == id) { t = y; lane = Json.Int(x, "lane") > 0 ? Json.Int(x, "lane") : i; }
                }
            }
            else if (Json.Int(Json.Obj(b, "current"), "id") == id) { t = Json.Obj(b, "current"); lane = 1; }
            if (t == null) return new Kv().Add("result", "ng").Add("reason", "not_running").ToString();
            try
            {
                k.Post("/api/booths/" + boothId + "/action", "{\"action\":\"end\",\"ticketId\":" + id + "}");
            }
            catch (ApiException ex)
            {
                return new Kv().Add("result", "ng").Add("reason", "server").Add("message", ex.Message)
                    .Add("number", Json.Str(t, "code")).ToString();
            }
            Log.Write("end " + Json.Str(t, "code") + " lane=" + lane);
            return new Kv().Add("result", "ok").Add("number", Json.Str(t, "code")).Add("booth", boothId)
                .Add("people", Json.Int(t, "people")).Add("lane", lane).Add("lanes", Lanes(b)).ToString();
        }

        static string HourMin(string iso) { return iso.Length >= 16 ? iso.Substring(11, 5) : ""; }

        // 次の組が無ければ理由コード
        static string NextOf(Dictionary<string, object> st, string boothId,
                             out Dictionary<string, object> b, out Dictionary<string, object> t)
        {
            t = null;
            b = FindBooth(st, boothId);
            if (boothId.Length == 0) return "no_booth";
            if (b == null) return "no_booth";
            t = Json.Obj(b, "next");
            if (t == null) return "no_waiting";
            return null;
        }

        // result=ok number= kind= slot= people= children= status=waiting|called waiting=<待ち組数> current=<体験中>
        static Kv NextKv(Dictionary<string, object> st, Dictionary<string, object> b, Dictionary<string, object> t)
        {
            return new Kv().Add("result", "ok").Add("number", Json.Str(t, "code")).Add("booth", Json.Str(b, "id"))
                .Add("kind", Json.Str(t, "type")).Add("slot", Json.Str(t, "slotTime"))
                .Add("people", Json.Int(t, "people")).Add("children", Math.Max(0, Json.Int(t, "children")))
                .Add("status", Json.Str(t, "status")).Add("waiting", Math.Max(0, Json.Int(b, "waitingCount")))
                .Add("lanes", Lanes(b)).Add("running", RunningCodes(b)).Add("id", Json.Int(t, "id"));
        }

        // ---- 判定 ----

        public class Judged
        {
            public string Result = "ok";
            public string Reason = "";
            public Kv Fields = new Kv();
            public Dictionary<string, object> Ticket;

            public string Reply()
            {
                Kv r = new Kv().Add("result", Result).Add("reason", Reason);
                r.Append(Fields);
                return r.ToString();
            }
        }

        static Judged Judge(Kiosk k, Dictionary<string, object> st, string key, string boothId)
        {
            Judged j = new Judged();
            Dictionary<string, object> inBooth;
            Dictionary<string, object> t = Find(st, key, out inBooth);
            if (t == null)
            {
                j.Result = "ng";
                StartRec rec;
                lock (started) started.TryGetValue(key, out rec);
                if (rec != null)
                {
                    j.Reason = "used";
                    j.Fields.Add("number", rec.Number).Add("booth", rec.Booth).Add("people", rec.People)
                        .Add("started_at", rec.StartedAt);
                }
                else j.Reason = k.PageExists(key) ? "closed" : "not_found";
                return j;
            }
            j.Ticket = t;
            Dictionary<string, object> b = FindBooth(st, boothId.Length > 0 ? boothId : Json.Str(t, "boothId"));
            Info(j.Fields, t, b, st);
            string status = Json.Str(t, "status");
            if (inBooth != null || status == "in_booth" || status == "done")
            {
                j.Fields.Add("started_at", JstTime(Json.Str(t, "startedAt")));
                j.Result = "ng"; j.Reason = "used"; return j;
            }
            if (boothId.Length > 0 && Json.Str(t, "boothId") != boothId) { j.Result = "ng"; j.Reason = "other_booth"; return j; }
            if (b == null)
            {
                j.Result = "ng"; j.Reason = "server";
                j.Fields.Add("message", "ブース " + boothId + " がありません");
                return j;
            }
            if (Json.Str(b, "status") == "stop") { j.Result = "ng"; j.Reason = "booth_stopped"; return j; }

            string reason = "";
            string type = Json.Str(t, "type");
            string slotTime = Json.Str(t, "slotTime");
            if (status == "absent") reason = "absent";
            else if (type == "queue" && status != "called" && Json.Int(Json.Obj(b, "next"), "id") != Json.Int(t, "id"))
                reason = "not_called";
            else if (type == "slot" && slotTime.Length > 0)
            {
                int now = Minutes(Json.Str(st, "now"));
                int slot = Minutes(slotTime);
                int slotMin = Json.Int(Json.Obj(st, "config"), "slotMinutes");
                if (slotMin <= 0) slotMin = 15;
                if (now >= 0 && slot >= 0)
                {
                    if (now < slot - EarlyMin) reason = "early";
                    else if (now >= slot + slotMin) reason = "late";
                }
            }
            if (reason.Length == 0 && Full(b)) reason = "busy";
            j.Result = reason.Length > 0 ? "warn" : "ok";
            j.Reason = reason;
            return j;
        }

        static Dictionary<string, object> Find(Dictionary<string, object> st, string key,
                                               out Dictionary<string, object> inBooth)
        {
            inBooth = null;
            foreach (string list in new string[] { "waiting", "absent" })
                foreach (object o in Json.Arr(st, list))
                {
                    Dictionary<string, object> t = o as Dictionary<string, object>;
                    if (t != null && Json.Str(t, "publicKey") == key) return t;
                }
            foreach (object o in Json.Arr(st, "booths"))
            {
                Dictionary<string, object> b = o as Dictionary<string, object>;
                foreach (Dictionary<string, object> t in Running(b))
                    if (Json.Str(t, "publicKey") == key) { inBooth = b; return t; }
            }
            return null;
        }

        // 体験中の組 (台の順)。running の無い古い API なら current の 1 組
        public static List<Dictionary<string, object>> Running(Dictionary<string, object> b)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            if (b == null) return list;
            if (b.ContainsKey("running"))
            {
                foreach (object o in Json.Arr(b, "running"))
                {
                    Dictionary<string, object> t = Json.Obj(o as Dictionary<string, object>, "ticket");
                    if (t != null) list.Add(t);
                }
            }
            else
            {
                Dictionary<string, object> cur = Json.Obj(b, "current");
                if (cur != null) list.Add(cur);
            }
            return list;
        }

        static int Lanes(Dictionary<string, object> b)
        {
            int n = Json.Int(b, "lanes");
            return n >= 1 ? n : 1;
        }

        // 全部の台が体験中か
        static bool Full(Dictionary<string, object> b) { return b != null && Running(b).Count >= Lanes(b); }

        // 台ごとの体験中の組 "1:A-003,2:A-002" (台の順)。running の無い古い API なら current を 1 台目に
        static string RunningLanes(Dictionary<string, object> b)
        {
            if (b == null) return "";
            StringBuilder sb = new StringBuilder();
            if (!b.ContainsKey("running"))
            {
                Dictionary<string, object> cur = Json.Obj(b, "current");
                return cur != null ? "1:" + Json.Str(cur, "code") : "";
            }
            int i = 0;
            foreach (object o in Json.Arr(b, "running"))
            {
                i++;
                Dictionary<string, object> r = o as Dictionary<string, object>;
                Dictionary<string, object> t = Json.Obj(r, "ticket");
                if (t == null) continue;
                int n = Json.Int(r, "lane");
                if (sb.Length > 0) sb.Append(',');
                sb.Append(n > 0 ? n : i).Append(':').Append(Json.Str(t, "code"));
            }
            return sb.ToString();
        }

        // その台で体験中の整理券 (いなければ null)
        static Dictionary<string, object> LaneTicket(Dictionary<string, object> b, int lane)
        {
            if (!b.ContainsKey("running")) return lane == 1 ? Json.Obj(b, "current") : null;
            foreach (object o in Json.Arr(b, "running"))
            {
                Dictionary<string, object> r = o as Dictionary<string, object>;
                if (r != null && Json.Int(r, "lane") == lane) return Json.Obj(r, "ticket");
            }
            return null;
        }

        static string RunningCodes(Dictionary<string, object> b)
        {
            StringBuilder sb = new StringBuilder();
            foreach (Dictionary<string, object> t in Running(b))
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append(Json.Str(t, "code"));
            }
            return sb.ToString();
        }

        static Dictionary<string, object> FindBooth(Dictionary<string, object> st, string id)
        {
            foreach (object o in Json.Arr(st, "booths"))
            {
                Dictionary<string, object> b = o as Dictionary<string, object>;
                if (b != null && Json.Str(b, "id") == id) return b;
            }
            return null;
        }

        // current は開始すると終える組 (全部の台が埋まっているときだけ。いちばん早く始めた組 = booths[].current)
        static void Info(Kv f, Dictionary<string, object> t, Dictionary<string, object> b, Dictionary<string, object> st)
        {
            Dictionary<string, object> cur = Full(b) ? Json.Obj(b, "current") : null;
            int cap = Json.Int(Json.Obj(st, "config"), "capacity");
            f.Add("number", Json.Str(t, "code")).Add("booth", Json.Str(t, "boothId")).Add("kind", Json.Str(t, "type"))
             .Add("slot", Json.Str(t, "slotTime")).Add("people", Json.Int(t, "people"))
             .Add("children", Math.Max(0, Json.Int(t, "children")))
             .Add("capacity", cap > 0 ? cap.ToString(CultureInfo.InvariantCulture) : "")
             .Add("current", cur != null && Json.Int(cur, "id") != Json.Int(t, "id") ? Json.Str(cur, "code") : "")
             .Add("lanes", b != null && Json.Int(b, "lanes") >= 1 ? Json.Int(b, "lanes").ToString(CultureInfo.InvariantCulture) : "")
             .Add("running", RunningCodes(b))
             .Add("running_lanes", RunningLanes(b))
             .Add("id", Json.Int(t, "id"))   // 不在の券を戻すとき (restore) に使う
             .Add("absent_at", AbsentAt(t));
        }

        // 不在にした時刻 (日本時間の HH:mm)。不在でなければ空
        static string AbsentAt(Dictionary<string, object> t)
        {
            if (Json.Str(t, "status") != "absent") return "";
            string at = JstTime(Json.Str(t, "absentAt"));
            return at.Length >= 16 ? at.Substring(11, 5) : "";
        }

        // "14:05" -> 845。読めなければ -1
        static int Minutes(string hm)
        {
            int c = hm.IndexOf(':');
            if (c <= 0) return -1;
            try
            {
                return int.Parse(hm.Substring(0, c), CultureInfo.InvariantCulture) * 60
                     + int.Parse(hm.Substring(c + 1), CultureInfo.InvariantCulture);
            }
            catch (FormatException) { return -1; }
        }

        // "2026-12-04T05:02:10.000Z" -> "2026-12-04T14:02:10" (日本時間)
        public static string JstTime(string utc)
        {
            if (utc.Length < 19) return "";
            try
            {
                DateTime t = DateTime.ParseExact(utc.Substring(0, 19), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                return t.AddHours(9).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch (FormatException) { return ""; }
        }
    }

    // key=value 行 (中継の応答と同じ形)。空の値は書かない
    public class Kv
    {
        readonly StringBuilder sb = new StringBuilder();

        public Kv Add(string k, string v)
        {
            if (v == null || v.Length == 0) return this;
            sb.Append(k).Append('=').Append(v.Replace('\r', ' ').Replace('\n', ' ')).Append('\n');
            return this;
        }

        public Kv Add(string k, int v) { return Add(k, v.ToString(CultureInfo.InvariantCulture)); }
        public void Append(Kv other) { sb.Append(other.sb.ToString()); }
        public override string ToString() { return sb.ToString(); }
    }

    // 受付 API (robot-kiosk) を呼ぶ。1 回の lookup / start の中で何回呼んでも、合わせて timeoutMs で打ち切る
    public class Kiosk
    {
        readonly string baseUrl, token;
        readonly int deadline;

        public Kiosk(string baseUrl, string token, int timeoutMs)
        {
            this.baseUrl = baseUrl.TrimEnd('/');
            this.token = token;
            deadline = unchecked(Environment.TickCount + timeoutMs);
        }

        // ---- IPv4 で送る ----
        // 本番の名前を引くと IPv6 のアドレスが先に返る。会場の Wi-Fi に IPv6 の出口が無いと、WinCE はそちらに
        // つなぎに行ったまま時間切れになる (PC は IPv4 に切り替えるが WinCE はしない)。
        // そこで名前を自分で引いて IPv4 のアドレスを選び、そこを「プロキシ」として要求を送る。要求の 1 行目は
        // GET http://<名前>/<パス> になり Host ヘッダーも名前のままなので、Cloudflare は普通の要求として受ける。
        // 名前を引くのは遅いことがある (16 分あけた後の 1 回目で 12 秒かかり、時間切れになった)。そこで
        //   - 一度引けたアドレスは、つながらなくなるまで使い続ける (Cloudflare のアドレスはめったに変わらない)
        //   - 5 分たったら、受付の操作とは別に裏で引き直す (Prefetch。画面の時計から呼ぶので、待たせない)
        //   - アドレスがまだ無いとき (起動直後) と、そのアドレスでつながらなかった後だけ、その場で引く
        static readonly object dnsLock = new object();
        static string dnsHost;
        static IPAddress dnsAddr;
        static int dnsTick;
        static bool dnsRefreshing;
        const int DnsRefreshMs = 5 * 60 * 1000;

        // 待機中に呼ぶ。アドレスが無いか古ければ、裏で引き直す
        public static void Prefetch(string baseUrl)
        {
            string host;
            try { host = new Uri(baseUrl).Host; }
            catch (Exception) { return; }
            IPAddress ip;
            if (IsIp(host, out ip)) return;
            lock (dnsLock)
            {
                if (dnsHost == host && dnsAddr != null && unchecked(Environment.TickCount - dnsTick) < DnsRefreshMs) return;
            }
            StartRefresh(host);
        }

        static void StartRefresh(string host)
        {
            lock (dnsLock)
            {
                if (dnsRefreshing) return;
                dnsRefreshing = true;
            }
            ThreadPool.QueueUserWorkItem(delegate(object o)
            {
                try { Resolve(host); }
                finally { lock (dnsLock) dnsRefreshing = false; }
            });
        }

        // 名前を引いて IPv4 のアドレスを覚える。引けなければ null (覚えていたものはそのまま)
        static IPAddress Resolve(string host)
        {
            IPAddress found = null;
            int t0 = Environment.TickCount;
            try
            {
                foreach (IPAddress a in Dns.GetHostEntry(host).AddressList)
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) { found = a; break; }
            }
            catch (Exception ex) { Log.Write("dns " + host + " failed: " + ex.Message + " (" + unchecked(Environment.TickCount - t0) + "ms)"); }
            if (found == null) return null;
            Log.Write("dns " + host + " -> " + found + " " + unchecked(Environment.TickCount - t0) + "ms");
            lock (dnsLock) { dnsHost = host; dnsAddr = found; dnsTick = Environment.TickCount; }
            return found;
        }

        static IPAddress Ipv4(string host)
        {
            IPAddress ip;
            if (IsIp(host, out ip)) return null;   // もともと IP なら何もしない
            lock (dnsLock)
            {
                if (dnsHost == host && dnsAddr != null)
                {
                    if (unchecked(Environment.TickCount - dnsTick) >= DnsRefreshMs) StartRefresh(host);
                    return dnsAddr;   // 古くても、まずは覚えているアドレスで送る
                }
            }
            return Resolve(host);
        }

        static bool IsIp(string host, out IPAddress ip)
        {
            ip = null;
            try { ip = IPAddress.Parse(host); return true; }
            catch (FormatException) { return false; }
        }

        public Dictionary<string, object> State()
        {
            Dictionary<string, object> st = Json.Parse(CallOk("GET", "/api/state", null)) as Dictionary<string, object>;
            if (st == null) throw new UpstreamException("サーバーの応答が変です");
            return st;
        }

        public void Post(string path, string json) { CallOk("POST", path, json); }
        public string PostRead(string path, string json) { return CallOk("POST", path, json); }
        public string Get(string path) { return CallOk("GET", path, null); }

        // 呼出状況ページがあるか (一覧に出ない体験済み・取消の券を見分ける)
        public bool PageExists(string publicKey)
        {
            string body;
            return Call("GET", "/t/" + publicKey, null, false, out body) == 200;
        }

        string CallOk(string method, string path, string json)
        {
            string body;
            int status = Call(method, path, json, true, out body);
            if (status >= 400)
            {
                string e = ErrorText(body);
                Log.Write("api " + method + " " + path + " -> " + status + " " + e);
                throw new ApiException(e.Length > 0 ? e : "サーバーがエラーを返しました (HTTP " + status + ")");
            }
            return body;
        }

        int Call(string method, string path, string json, bool auth, out string body)
        {
            int left = unchecked(deadline - Environment.TickCount);
            if (left < 300) throw new UpstreamException("応答がありません (時間切れ)");
            Uri uri = new Uri(baseUrl + path);
            int t0 = Environment.TickCount;   // 何に時間がかかったかをログに残す (待ち時間の調べ用)
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(uri);
            IPAddress v4 = Ipv4(uri.Host);
            if (v4 != null) req.Proxy = new WebProxy(v4.ToString(), uri.Port);
            req.Method = method;
            req.Timeout = left;
            req.ReadWriteTimeout = left;
            req.KeepAlive = false;
            req.AllowAutoRedirect = false;
            req.UserAgent = "bht-ticket-reader/2";
            if (auth) req.Headers["Authorization"] = "Bearer " + token;
            try
            {
                if (json != null)
                {
                    byte[] data = Encoding.UTF8.GetBytes(json);
                    req.ContentType = "application/json";
                    req.ContentLength = data.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                }
                using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
                {
                    body = Read(res);
                    Log.Write("api " + method + " " + path + " " + (int)res.StatusCode + " " + unchecked(Environment.TickCount - t0) + "ms");
                    return Check((int)res.StatusCode, body);
                }
            }
            catch (WebException ex)
            {
                HttpWebResponse res = ex.Response as HttpWebResponse;
                if (ex.Status == WebExceptionStatus.ProtocolError && res != null)
                {
                    try { body = Read(res); } catch (Exception) { body = ""; }
                    finally { res.Close(); }
                    Log.Write("api " + method + " " + path + " " + (int)res.StatusCode + " " + unchecked(Environment.TickCount - t0) + "ms");
                    return Check((int)res.StatusCode, body);
                }
                Log.Write("api " + method + " " + path + " failed: " + ex.Status + (v4 != null ? " via " + v4 : "") + " " + unchecked(Environment.TickCount - t0) + "ms");
                if (v4 != null) lock (dnsLock) dnsAddr = null;   // 次は名前を引き直す
                throw new UpstreamException(Describe(ex.Status));
            }
        }

        static int Check(int status, string body)
        {
            if (status == 401) throw new UpstreamException("API のトークンが違います");
            if (status >= 300 && status < 400) throw new UpstreamException("サーバーが転送を返しました (HTTP " + status + ")");
            if (status >= 500) throw new UpstreamException("サーバーのエラー (HTTP " + status + ")");
            return status;
        }

        static string Read(HttpWebResponse res)
        {
            using (StreamReader r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                return r.ReadToEnd();
        }

        static string ErrorText(string body)
        {
            try
            {
                string e = Json.Str(Json.Parse(body) as Dictionary<string, object>, "error");
                return e.Length > 60 ? e.Substring(0, 60) : e;
            }
            catch (Exception) { return ""; }
        }

        static string Describe(WebExceptionStatus s)
        {
            switch (s)
            {
                case WebExceptionStatus.Timeout: return "応答がありません (時間切れ)";
                case WebExceptionStatus.NameResolutionFailure: return "サーバーが見つかりません (DNS)";
                case WebExceptionStatus.ConnectFailure: return "サーバーにつながりません";
                case WebExceptionStatus.ConnectionClosed:
                case WebExceptionStatus.ReceiveFailure: return "応答が途中で切れました";
                case WebExceptionStatus.SendFailure: return "送信に失敗しました";
            }
            return "通信エラー (" + s + ")";
        }
    }

    // 小さな JSON 読み取り (CF 3.5 には JSON の部品が無い)。
    // object は Dictionary<string, object> / List<object> / string / double / bool / null
    public static class Json
    {
        public static object Parse(string s)
        {
            int i = 0;
            object v = Value(s, ref i);
            Ws(s, ref i);
            if (i != s.Length) throw new FormatException("JSON の後ろに余計なもの");
            return v;
        }

        public static string Str(Dictionary<string, object> o, string k)
        {
            object v;
            if (o == null || !o.TryGetValue(k, out v) || v == null) return "";
            if (v is string) return (string)v;
            if (v is double) return ((double)v).ToString(CultureInfo.InvariantCulture);
            return "";
        }

        // 数でなければ -1
        public static int Int(Dictionary<string, object> o, string k)
        {
            object v;
            if (o == null || !o.TryGetValue(k, out v) || !(v is double)) return -1;
            return (int)(double)v;
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> o, string k)
        {
            object v;
            if (o == null || !o.TryGetValue(k, out v)) return null;
            return v as Dictionary<string, object>;
        }

        public static List<object> Arr(Dictionary<string, object> o, string k)
        {
            object v;
            if (o == null || !o.TryGetValue(k, out v) || !(v is List<object>)) return new List<object>();
            return (List<object>)v;
        }

        static void Ws(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
        }

        static object Value(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("JSON が途中で終わっています");
            char c = s[i];
            if (c == '{')
            {
                Dictionary<string, object> o = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = String(s, ref i);
                    Ws(s, ref i);
                    Expect(s, ref i, ':');
                    o[k] = Value(s, ref i);
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    Expect(s, ref i, '}');
                    return o;
                }
            }
            if (c == '[')
            {
                List<object> a = new List<object>();
                i++; Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (true)
                {
                    a.Add(Value(s, ref i));
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    Expect(s, ref i, ']');
                    return a;
                }
            }
            if (c == '"') return String(s, ref i);
            if (Word(s, ref i, "true")) return true;
            if (Word(s, ref i, "false")) return false;
            if (Word(s, ref i, "null")) return null;
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == st) throw new FormatException("JSON の値が読めません");
            return double.Parse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        static bool Word(string s, ref int i, string w)
        {
            if (string.CompareOrdinal(s, i, w, 0, w.Length) != 0) return false;
            i += w.Length;
            return true;
        }

        static void Expect(string s, ref int i, char c)
        {
            if (i >= s.Length || s[i] != c) throw new FormatException("JSON に " + c + " がありません");
            i++;
        }

        static string String(string s, ref int i)
        {
            Expect(s, ref i, '"');
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new FormatException("JSON の文字列が閉じていません");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException("JSON の文字列が閉じていません");
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("JSON の \\u が短い");
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break;   // \" \\ \/
                }
            }
        }
    }
}
