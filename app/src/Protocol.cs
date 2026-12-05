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
        public string Current = "";     // 開始すると終える組の番号 (全部の台が体験中のとき)
        public int Lanes = -1;          // ブースの同時体験数
        public string Running = "";     // 体験中の番号 (台の順、カンマ区切り)
        public string StartedAt = "";   // 日本時間 2026-12-04T14:02:10
        public string Message = "";     // サーバーの日本語のエラー文
        public bool Dup;
        public string Id = "";          // 整理券の id (不在の券を戻すとき)
        public string AbsentAt = "";    // 不在にした時刻 HH:mm
        public string Job = "";         // 印刷の依頼の id (print-jobs)
        public string ClaimedBy = "";   // 印刷した受付端末の名前
        public string PrintError = "";  // 発券はできたが印刷を頼めなかった理由
        public string RunningLanes = "";   // 台ごとの体験中 "1:A-003,2:A-002"
        public int Lane = -1;              // 開始した台 (指定したとき)
        public string Position = "";    // 不在から戻した: call | front | back
        public string Status = "";      // 呼び出し: 次の組の状態 waiting | called
        public int Waiting = -1;        // 呼び出し: ブースの待ち組数
        public List<string[]> Rows = new List<string[]>();     // 待ち一覧: 番号, slot|queue, 枠, 人数, waiting|called, id
        public List<string[]> Runs = new List<string[]>();     // 待ち一覧: 体験中 (台, 番号, 人数, 始めた時刻, id)
        public List<string[]> Absent = new List<string[]>();   // 待ち一覧: 不在 (番号, slot|queue, 枠, 人数, absent, id)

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
                    case "position": r.Position = Clip(v, 8); break;
                    case "running_lanes": r.RunningLanes = Clip(v, 80); break;
                    case "lane": r.Lane = Text.ToCount(v); break;
                    case "id": r.Id = Clip(v, 10); break;
                    case "absent_at": r.AbsentAt = Clip(v, 5); break;
                    case "job": r.Job = Clip(v, 10); break;
                    case "claimed_by": r.ClaimedBy = Clip(v, 24); break;
                    case "print_error": r.PrintError = Clip(v, 40); break;
                    case "status": r.Status = Clip(v, 12); break;
                    case "lanes": r.Lanes = Text.ToCount(v); break;
                    case "running": r.Running = Clip(v, 60); break;
                    case "row": if (r.Rows.Count < 200) r.Rows.Add(v.Split('|')); break;
                    case "absent": if (r.Absent.Count < 200) r.Absent.Add(v.Split('|')); break;
                    case "run": if (r.Runs.Count < 10) r.Runs.Add(v.Split('|')); break;
                    case "waiting": r.Waiting = v.Length > 0 && v.Length <= 4 ? Text.ToCount(v.Length > 2 ? "99" : v) : -1; break;
                }
            }
            return r;
        }

        private static string Clip(string s, int n) { return s.Length > n ? s.Substring(0, n) : s; }

        // "2026-11-03T14:02:10" -> "14:02"
        public string StartedTime
        {
            get { return StartedAt.Length >= 16 ? StartedAt.Substring(11, 5) : ""; }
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
                case "used": return "使用済みの整理券";
                case "closed": return "体験済みか取消の整理券";
                case "bad_qr": return "整理券のQRではありません";
                case "reservation": return "予約のQRです";
                case "bad_count": return "人数が正しくありません";
                case "other_booth": return "別のブースの整理券";
                case "booth_stopped": return "ブースが停止中です";
                case "server": return "サーバーで断られました";
                case "auth": return "中継の鍵が合いません";
                case "early": return "まだ時間枠の前です";
                case "late": return "時間枠を過ぎています";
                case "not_called": return "まだ呼び出していない番号";
                case "absent": return "不在にした番号";
                case "busy": return "前の組が体験中です";
                case "no_waiting": return "待っている組がいません";
                case "no_booth": return "ブースが設定されていません";
                case "relay_mode": return "中継では呼び出せません";
                case "not_running": return "その組はもう体験中ではありません";
                case "gone": return "一覧から外れました (体験中・取消など)";
            }
            return reason.Length > 0 ? reason : "不明な応答";
        }
    }

    // ticket.ini (key=value、# か ; で始まる行はコメント)。CE には GetPrivateProfileString が無いので自前で読む。
    public class Config
    {
        public string Server = "http://192.168.0.10:8080";   // 中継 (relay.py) を動かす PC
        public string Booth = "A";          // この端末を置くブース。空ならブースを見ない
        public string Booths = "ABC";       // 設定画面の「ブースを変える」で順に切り替えるブース
        public string ReaderKey = "";       // 中継の relay.ini の reader_key= と同じ値
        public string Api = "http://robot-kiosk.rione.workers.dev";   // 受付 API (直接呼ぶとき)。http のみ
        public string Token = "";           // STAFF_TOKEN。書けば中継を通さず受付 API を直接呼ぶ
        public string PrintTerminal = "";   // 整理券を印刷させる受付端末の名前。空ならどの受付端末でもよい
        public bool Direct { get { return Token.Length > 0; } }
        public string Target { get { return Direct ? Api : Server; } }   // 画面とログに出す相手
        public int TimeoutMs = 8000;
        public int ReadBeepHz = 1300;       // 読み取った瞬間の音の高さ (Hz)。0 なら鳴らさない
        public int ResultMs = 3000;         // OK の結果画面から待機に戻るまで (0 なら戻らない)
        public int KeyClear = 0x1B;         // やめる・戻る (Keys.Escape)。実機の ESC キー
        public int KeyBack = 0x08;
        public int KeySettings = 0x73;      // 5 回続けて押すと設定画面 (Keys.F4)          // これも「やめる・戻る」(Keys.Back)。実機の BKSP キー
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
                case "api":
                    if (!v.StartsWith("http://")) return false;   // WinCE の TLS は本番の証明書に対応していない
                    Api = v.TrimEnd('/');
                    return true;
                case "token":
                    foreach (char c in v) if (c < '!' || c > '~') return false;
                    Token = v;
                    return true;
                case "print_terminal":
                    if (v.Length > 24) return false;
                    foreach (char c in v) if (c < ' ' || c == '"' || c == '\\') return false;
                    PrintTerminal = v;
                    return true;
                case "reader_key":
                    foreach (char c in v) if (c < '!' || c > '~') return false;
                    ReaderKey = v;
                    return true;
                case "timeout_ms": if (!Num(v, out n) || n < 500) return false; TimeoutMs = n; return true;
                case "read_beep_hz": if (!Num(v, out n) || (n != 0 && (n < 200 || n > 5000))) return false; ReadBeepHz = n; return true;
                case "result_ms": if (!Num(v, out n)) return false; ResultMs = n; return true;
                case "key_clear": if (!Num(v, out n) || n < 1 || n > 255) return false; KeyClear = n; return true;
                case "key_back": if (!Num(v, out n) || n < 1 || n > 255) return false; KeyBack = n; return true;
                case "booths":
                    v = v.Replace(",", "").Replace(" ", "");
                    if (v.Length == 0 || v.Length > 26) return false;
                    foreach (char c in v) if (c < 'A' || c > 'Z') return false;
                    Booths = v;
                    return true;
                case "key_settings": if (!Num(v, out n) || n < 1 || n > 255) return false; KeySettings = n; return true;
            }
            return true;   // 知らないキーは無視 (新しい版の ini を古い exe で読んでも動くように)
        }

        // ticket.ini の key= の行を書き換える (無ければ最後に足す)。ほかの行とコメントはそのまま
        public static void SaveValue(string path, string key, string value)
        {
            string text = "";
            if (File.Exists(path))
                using (StreamReader r = new StreamReader(path, Encoding.UTF8, true)) text = r.ReadToEnd();
            StringBuilder sb = new StringBuilder();
            bool done = false;
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw;
                string t = line.Trim();
                int eq = t.IndexOf('=');
                if (!done && t.Length > 0 && t[0] != '#' && t[0] != ';' && eq > 0 && t.Substring(0, eq).Trim() == key)
                {
                    line = key + "=" + value;
                    done = true;
                }
                sb.Append(line).Append("\r\n");
            }
            string outText = sb.ToString();
            while (outText.EndsWith("\r\n\r\n")) outText = outText.Substring(0, outText.Length - 2);
            if (!done) outText += key + "=" + value + "\r\n";
            string tmp = path + ".new";
            using (StreamWriter w = new StreamWriter(tmp, false, new UTF8Encoding(false))) w.Write(outText);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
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
