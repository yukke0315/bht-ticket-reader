// 画面や通信に依存しない部分: レシートの QR の解析、中継 (relay/relay.py) の応答 (key=value 行) の解析、
// 理由コードの文言、設定ファイル、時計。
// .NET CF 3.5 と PC の .NET の両方でそのままコンパイルできる書き方にしている (C# 3.0)。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TicketReader
{
    public enum ResultKind { None, Ok, Warn, Ng }

    // 中継の GET /tickets/{publicKey} と POST /tickets/{publicKey}/start の応答
    public class ApiResult
    {
        public ResultKind Result;
        public string Reason = "";
        public string Number = "";
        public string Booth = "";
        public string Kind = "";        // slot | queue
        public string Slot = "";        // 14:00
        public int People = -1;         // 不明なら -1
        public int Children = -1;
        public int Capacity = -1;       // 1 組の上限 (API の config.capacity)
        public string Current = "";     // ブースで体験中の番号 (busy のとき)
        public string StartedAt = "";   // 日本時間 2026-12-04T14:02:10
        public string Message = "";     // サーバーの日本語のエラー文
        public bool Dup;
        public int Waiting = -1;        // 待ち一覧: 待っている組数
        public List<QueueItem> Items = new List<QueueItem>();   // 待ち一覧: 案内する順

        public static ApiResult Parse(string body)
        {
            ApiResult r = new ApiResult();
            foreach (string raw in body.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                switch (k)
                {
                    case "result":
                        if (v == "ok") r.Result = ResultKind.Ok;
                        else if (v == "warn") r.Result = ResultKind.Warn;
                        else if (v == "ng") r.Result = ResultKind.Ng;
                        break;
                    case "reason": r.Reason = Clip(v, 24); break;
                    case "number": r.Number = Clip(v, 8); break;
                    case "booth": r.Booth = Clip(v, 2); break;
                    case "kind": r.Kind = Clip(v, 8); break;
                    case "slot": r.Slot = Clip(v, 5); break;
                    case "people": r.People = Text.ToCount(v); break;
                    case "children": r.Children = Text.ToCount(v); break;
                    case "capacity": r.Capacity = Text.ToCount(v); break;
                    case "current": r.Current = Clip(v, 8); break;
                    case "started_at": r.StartedAt = Clip(v, 20); break;
                    case "message": r.Message = Clip(v, 40); break;
                    case "dup": r.Dup = v == "1"; break;
                    case "waiting": r.Waiting = Text.ToInt(v, 4); break;
                    case "item":
                        QueueItem q = QueueItem.Parse(v);
                        if (q != null && r.Items.Count < 50) r.Items.Add(q);
                        break;
                }
            }
            return r;
        }

        internal static string Clip(string s, int n) { return s.Length > n ? s.Substring(0, n) : s; }

        // "2026-11-03T14:02:10" -> "14:02"
        public string StartedTime
        {
            get { return StartedAt.Length >= 16 ? StartedAt.Substring(11, 5) : ""; }
        }
    }

    // 待ち一覧の 1 行  item=<id>,<番号>,<slot|queue>,<枠>,<人数>,<waiting|called>
    public class QueueItem
    {
        public int Id;
        public string Code = "";
        public string Kind = "";
        public string Slot = "";
        public int People = -1;
        public string Status = "";

        public static QueueItem Parse(string v)
        {
            string[] p = v.Split(',');
            if (p.Length < 6) return null;
            QueueItem q = new QueueItem();
            q.Id = Text.ToInt(p[0], 9);
            if (q.Id < 0 || p[1].Length == 0) return null;
            q.Code = ApiResult.Clip(p[1], 8);
            q.Kind = ApiResult.Clip(p[2], 8);
            q.Slot = ApiResult.Clip(p[3], 5);
            q.People = Text.ToCount(p[4]);
            q.Status = ApiResult.Clip(p[5], 12);
            return q;
        }

        public bool Called { get { return Status == "called"; } }

        // "10:30 の枠" / "順番待ち"
        public string Where { get { return Kind == "slot" && Slot.Length > 0 ? Slot + " の枠" : "順番待ち"; } }

        // 一覧の 2 列目: "10:30  2名" / "待ち  2名"
        public string Detail
        {
            get { return (Kind == "slot" && Slot.Length > 0 ? Slot : "待ち") + "  " + (People >= 1 ? People + "名" : ""); }
        }
    }

    // レシートの QR。中身は呼出状況ページの URL  https://robot-kiosk.rione.workers.dev/t/<publicKey>
    // publicKey (推測されにくい 18 文字) を中継に渡して券を探してもらう。ホストは見ない (テスト用のサーバーでも読めるように)。
    // Web 予約の QR (RKR:K7M2QX9A) は発券機で整理券に替えるものなので、ここでは通さない。
    public static class ReceiptQr
    {
        // publicKey を返す。違えば null と理由コード (bad_qr / reservation)
        public static string Parse(string text, out string reason)
        {
            reason = "bad_qr";
            if (text == null || text.Length > 200) return null;
            if (text.StartsWith("RKR:") || text.StartsWith("rkr:")) { reason = "reservation"; return null; }
            if (!(text.StartsWith("https://") || text.StartsWith("http://"))) return null;
            int i = text.IndexOf("/t/", text.IndexOf("//") + 2);
            if (i < 0) return null;
            string key = text.Substring(i + 3);
            int cut = key.IndexOfAny(new char[] { '?', '#', '/' });
            if (cut >= 0)
            {
                if (key[cut] == '/' && cut != key.Length - 1) return null;   // /t/xxx/yyy は違う
                key = key.Substring(0, cut);
            }
            if (key.Length < 8 || key.Length > 64) return null;
            foreach (char c in key)
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                    return null;
            reason = "";
            return key;
        }

        // スキャナーの生データから前後の空白・改行を落とす
        public static string Clean(string raw)
        {
            return raw == null ? "" : raw.Trim(' ', '\r', '\n', '\t', '\0');
        }
    }

    public static class Text
    {
        public static int ToCount(string s)
        {
            if (s.Length == 0 || s.Length > 2) return -1;
            foreach (char c in s) if (c < '0' || c > '9') return -1;
            return int.Parse(s, CultureInfo.InvariantCulture);
        }

        // 0 以上の整数 (最大 digits 桁)。違えば -1
        public static int ToInt(string s, int digits)
        {
            if (s.Length == 0 || s.Length > digits) return -1;
            foreach (char c in s) if (c < '0' || c > '9') return -1;
            return int.Parse(s, CultureInfo.InvariantCulture);
        }
    }

    // 時計 (画面の右上に出すだけ。時間枠の判定はサーバーの時刻で中継がする)。シミュレーターではずらせる
    public static class Clock
    {
        public static TimeSpan Offset = TimeSpan.Zero;
        public static DateTime Now { get { return DateTime.Now + Offset; } }
    }

    public static class Messages
    {
        public static string Reason(string reason)
        {
            switch (reason)
            {
                case "not_found": return "今日の整理券にありません";
                case "used": return "使用済みの券";
                case "closed": return "体験済みか取消の券";
                case "bad_qr": return "整理券のQRではありません";
                case "reservation": return "予約のQRです";
                case "bad_count": return "人数が正しくありません";
                case "other_booth": return "別のブースの券";
                case "booth_stopped": return "ブースが停止中です";
                case "server": return "サーバーで断られました";
                case "auth": return "中継の鍵が合いません";
                case "early": return "まだ時間枠の前です";
                case "late": return "時間枠を過ぎています";
                case "not_called": return "まだ呼んでいない";
                case "absent": return "不在にした券";
                case "busy": return "前の組が体験中です";
                case "not_waiting": return "もう待ちにいません";
                case "no_booth": return "ブースが決まっていません";
            }
            return reason.Length > 0 ? reason : "不明な応答";
        }
    }

    // ticket.ini (key=value、# か ; で始まる行はコメント)。CE には GetPrivateProfileString が無いので自前で読む。
    public class Config
    {
        public string Server = "http://192.168.0.10:8080";   // 中継 (relay.py) を動かす PC
        public string Booth = "A";          // この端末を置くブース。空ならブースを見ない
        public string ReaderKey = "";       // 中継の relay.ini の reader_key= と同じ値
        public int TimeoutMs = 8000;
        public int ResultMs = 3000;         // OK の結果画面から待機に戻るまで (0 なら戻らない)
        public int KeyClear = 0x1B;         // やめる・戻る (Keys.Escape)。実機の ESC キー
        public int KeyBack = 0x08;          // これも「やめる・戻る」(Keys.Back)。実機の BKSP キー
        public string Booths = "ABC";       // 設定画面の「ブースを変える」で順に切り替えるブース
        public List<string> Errors = new List<string>();

        public static Config Load(string path)
        {
            Config c = new Config();
            if (!File.Exists(path)) { c.Errors.Add("ticket.ini がありません (既定値で動きます)"); return c; }
            using (StreamReader r = new StreamReader(path, Encoding.UTF8, true))
                c.Parse(r.ReadToEnd());
            return c;
        }

        public void Parse(string text)
        {
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) { Errors.Add("読めない行: " + line); continue; }
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (!Set(k, v)) Errors.Add("値が変です: " + line);
            }
        }

        private bool Set(string k, string v)
        {
            int n;
            switch (k)
            {
                case "server":
                    if (!v.StartsWith("http://")) return false;
                    Server = v.TrimEnd('/');
                    return true;
                case "booth":
                    if (v.Length > 1 || (v.Length == 1 && (v[0] < 'A' || v[0] > 'Z'))) return false;
                    Booth = v;
                    return true;
                case "reader_key":
                    foreach (char c in v) if (c < '!' || c > '~') return false;
                    ReaderKey = v;
                    return true;
                case "timeout_ms": if (!Num(v, out n) || n < 500) return false; TimeoutMs = n; return true;
                case "result_ms": if (!Num(v, out n)) return false; ResultMs = n; return true;
                case "key_clear": if (!Num(v, out n) || n < 1 || n > 255) return false; KeyClear = n; return true;
                case "key_back": if (!Num(v, out n) || n < 1 || n > 255) return false; KeyBack = n; return true;
                case "booths":
                    v = v.Replace(",", "").Replace(" ", "");
                    if (v.Length == 0 || v.Length > 26) return false;
                    foreach (char c in v) if (c < 'A' || c > 'Z') return false;
                    Booths = v;
                    return true;
            }
            return true;   // 知らないキーは無視 (新しい版の ini を古い exe で読んでも動くように)
        }

        // ini の key= の行を書き換える (なければ足す)。ほかの行とコメントはそのまま残す
        public static bool SaveValue(string path, string key, string value)
        {
            try
            {
                List<string> lines = new List<string>();
                if (File.Exists(path))
                    using (StreamReader r = new StreamReader(path, Encoding.UTF8, true))
                    {
                        string line;
                        while ((line = r.ReadLine()) != null) lines.Add(line);
                    }
                bool done = false;
                for (int i = 0; i < lines.Count && !done; i++)
                {
                    string t = lines[i].Trim();
                    int eq = t.IndexOf('=');
                    if (eq > 0 && t[0] != '#' && t[0] != ';' && t.Substring(0, eq).Trim() == key)
                    {
                        lines[i] = key + "=" + value;
                        done = true;
                    }
                }
                if (!done) lines.Add(key + "=" + value);
                using (StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(false)))
                    foreach (string l in lines) w.WriteLine(l);
                return true;
            }
            catch (Exception) { return false; }
        }

        // 10 進か 0x で始まる 16 進
        private static bool Num(string v, out int n)
        {
            n = 0;
            try
            {
                if (v.StartsWith("0x") || v.StartsWith("0X"))
                    n = int.Parse(v.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                else
                    n = int.Parse(v, NumberStyles.None, CultureInfo.InvariantCulture);
                return true;
            }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
        }
    }
}
