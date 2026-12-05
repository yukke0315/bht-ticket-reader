// 起動時の時刻合わせ。端末の時計は電源が切れると戻ることがあるので、ネットの時刻に合わせる。
//   1. NTP (UDP 123) で time_server の順に聞く
//   2. NTP が通らないネットワークでは、time_url の HTTP 応答の Date ヘッダーを使う
// 合うまで 30 秒ごとに試し (Wi-Fi が後からつながることがある)、合ったあとは 6 時間ごとに合わせ直す。
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace BhtAgent
{
    class Clock
    {
        readonly Agent agent;
        public string[] Servers = { "ntp.nict.jp", "time.google.com", "pool.ntp.org" };
        public string Url = "http://www.google.com/";
        public double ZoneHours = 9;   // 端末の時計は日本時間で合わせる
        public bool Enabled = true;

        const int RetryMs = 30 * 1000, ResyncMs = 6 * 60 * 60 * 1000;

        public Clock(Agent a) { agent = a; }

        public void Start()
        {
            if (!Enabled) return;
            Thread t = new Thread(new ThreadStart(Loop));
            t.IsBackground = true;
            t.Start();
        }

        void Loop()
        {
            Thread.Sleep(3000);
            while (true)
            {
                bool ok = false;
                try { ok = SyncOnce(); }
                catch (Exception e) { Agent.Log("時刻合わせ失敗: " + e.Message); }
                Thread.Sleep(ok ? ResyncMs : RetryMs);
            }
        }

        // 合わせられたら true
        public bool SyncOnce()
        {
            if (!Agent.HasNetwork()) return false;
            string from = null;
            DateTime utc = DateTime.MinValue;
            foreach (string s in Servers)
            {
                try { utc = Ntp(s); from = s; break; }
                catch { }
            }
            if (from == null && Url.Length > 0)
            {
                try { utc = HttpDate(Url); from = Url; }
                catch { }
            }
            if (from == null) return false;

            DateTime local = utc.AddHours(ZoneHours);
            double diff = (local - DateTime.Now).TotalSeconds;
            if (Math.Abs(diff) >= 2)
            {
                Native.SetTime(local);
                string d = Math.Abs(diff) < 120 ? ((int)Math.Round(diff)).ToString("+0;-0") + " 秒"
                         : Math.Abs(diff) < 2 * 86400 ? (diff / 60).ToString("+0;-0") + " 分"
                         : (diff / 86400).ToString("+0;-0") + " 日";
                agent.Note("時刻合わせ " + local.ToString("HH:mm:ss") + " (" + d + ", " + from + ")");   // ログにも残る
            }
            else Agent.Log("時刻は合っています (" + from + ")");
            return true;
        }

        static DateTime Ntp(string host)
        {
            IPAddress ip = null;
            foreach (IPAddress a in Dns.GetHostEntry(host).AddressList)
                if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; }
            if (ip == null) throw new Exception("アドレスなし");
            using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                byte[] req = new byte[48];
                req[0] = 0x1B;   // LI 0, VN 3, Mode 3 (client)
                int t0 = Environment.TickCount;
                s.SendTo(req, new IPEndPoint(ip, 123));
                if (!s.Poll(3 * 1000 * 1000, SelectMode.SelectRead)) throw new Exception("応答なし");
                byte[] res = new byte[48];
                EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                if (s.ReceiveFrom(res, ref ep) < 48) throw new Exception("短い応答");
                int rtt = Environment.TickCount - t0;
                if ((res[0] & 0x07) != 4 || res[1] == 0) throw new Exception("サーバーの応答が不正");
                ulong sec = Be32(res, 40), frac = Be32(res, 44);
                if (sec == 0) throw new Exception("時刻なし");
                double ms = sec * 1000.0 + frac * 1000.0 / 4294967296.0 + rtt / 2.0;
                return new DateTime(1900, 1, 1).AddMilliseconds(ms);
            }
        }

        static DateTime HttpDate(string url)
        {
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
            r.Method = "HEAD";
            r.Timeout = 8000;
            r.AllowAutoRedirect = false;
            using (HttpWebResponse res = (HttpWebResponse)r.GetResponse())
            {
                string d = res.Headers["Date"];
                if (d == null || d.Length == 0) throw new Exception("Date ヘッダーなし");
                // RFC 1123 ("Thu, 05 Dec 2026 03:07:06 GMT")。"r" は変換せずにそのまま読むので UTC のまま
                return DateTime.ParseExact(d.Trim(), "r", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        static ulong Be32(byte[] b, int o)
        {
            return ((ulong)b[o] << 24) | ((ulong)b[o + 1] << 16) | ((ulong)b[o + 2] << 8) | b[o + 3];
        }
    }
}
