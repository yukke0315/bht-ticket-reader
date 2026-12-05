// 初期設定（agent.ini の鍵がまだない端末）
//
//   1. microSD などから起動されたら、自分を \Flash に写して、そちらを立ち上げ直す（SelfInstall）
//   2. Wi-Fi: Wi-Fi の QR（WIFI:T:WPA;S:<SSID>;P:<パスワード>;; スマホと同じ形）をスキャンすると、
//      そのネットワークのプロファイルを作ってつなぐ（DNWA.BHTCL.RF.Profile）
//   3. ペアリング: 画面に 6 桁の番号を出す。PC で `bhtctl.py pair` を実行してその番号を打つと、
//      PC の agent.ini の鍵が届き、\Flash\agent.ini に保存して普通の待ち受けになる
//
// セットアップ用 QR（bhtctl.py setup-qr）を読めば、Wi-Fi とペアリングが 1 回で済む:
//   BHTSETUP:1;S:<SSID>;T:WPA;P:<パスワード>;H:<PC のアドレス>;O:<ポート>;K:<使い捨ての合言葉>;;
//   Wi-Fi につないだあと、端末から PC につなぎに行き、鍵を受け取る（SetupLink）。S を省くと Wi-Fi はそのまま。
//   合言葉は setup-qr が動いている間だけ使える。端末と PC は、お互いに合言葉を知っていることを HMAC で確かめる。
//   鍵は端末の公開鍵で暗号にして送るので、QR を撮られても、通信を見られても鍵は漏れない。
//
// ペアリングのしくみ
//   - 端末はその場で RSA の鍵の組を作る。6 桁の番号は公開鍵の SHA-1 から作る（PairCode）
//   - PC は公開鍵をもらい、打った番号と公開鍵が合うかを確かめる（別の端末・なりすましに鍵を渡さない）
//   - PC は「番号 \t 鍵」を公開鍵で暗号にして送る（PKCS#1 v1.5）。同じ LAN で見られても鍵は読めない
//   - 端末は番号が合うときだけ受け取る（画面を見ていない人はペアリングできない）。5 回違えば番号を作り直す
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
#if !DESKTOP
using DNWA.BHTCL;
#endif

namespace BhtAgent
{
    class Setup
    {
        readonly Agent agent;
        RSACryptoServiceProvider rsa;
        public string Code = "";          // 画面に出す 6 桁（作っている間は ""）
        public string WifiState = "";     // 画面に出す Wi-Fi の様子
        int misses;
        volatile bool stopped;

        public Setup(Agent a) { agent = a; }

        public void Begin()
        {
            stopped = false;
            WifiState = Agent.HasNetwork() ? "Wi-Fi はつながっています" : "Wi-Fi につながっていません";
            Thread t = new Thread(new ThreadStart(NewKey)); t.IsBackground = true; t.Start();
            // スキャナーと Wi-Fi は DNWA の DLL を使う。DLL がなくてもペアリングはできるようにする
            try { Wifi.StartScanner(this); }
            catch (Exception e) { WifiState = "スキャナーが使えません（DNWA の DLL を確かめてください）"; Log2(e); }
            agent.Note("初期設定を始めます");
        }

        public void End()
        {
            stopped = true;
            try { Wifi.StopScanner(); } catch (Exception e) { Log2(e); }
        }

        static void Log2(Exception e) { Agent.Log("初期設定: " + e.GetType().Name + " " + e.Message); }

        // 鍵の組を作る（端末では数秒かかることがある）
        void NewKey()
        {
            lock (this) { Code = ""; }
            agent.Changed2();
            RSACryptoServiceProvider r = new RSACryptoServiceProvider(1024);
            RSAParameters p = r.ExportParameters(false);
            lock (this) { rsa = r; misses = 0; Code = PairCode(p.Modulus, p.Exponent); }
            Agent.Log("ペアリングの番号を作りました");
            agent.Changed2();
        }

        public static string PairCode(byte[] modulus, byte[] exponent)
        {
            byte[] all = new byte[modulus.Length + exponent.Length];
            Array.Copy(modulus, all, modulus.Length);
            Array.Copy(exponent, 0, all, modulus.Length, exponent.Length);
            byte[] h = new SHA1Managed().ComputeHash(all);
            uint v = ((uint)h[0] << 24) | ((uint)h[1] << 16) | ((uint)h[2] << 8) | h[3];
            return (v % 1000000).ToString("000000");
        }

        // PC に渡す公開鍵: base64(modulus) \t base64(exponent)
        public byte[] PublicKey()
        {
            lock (this)
            {
                if (rsa == null) throw new Exception("番号を作っています。少し待ってからやり直してください");
                RSAParameters p = rsa.ExportParameters(false);
                return Encoding.UTF8.GetBytes(Convert.ToBase64String(p.Modulus) + "\t" + Convert.ToBase64String(p.Exponent));
            }
        }

        // PC からの「番号 \t 鍵」(暗号) を受け取る。合えば agent.ini に保存してペアリング完了
        public void Pair(byte[] secret, string pc)
        {
            string code, key;
            lock (this)
            {
                if (rsa == null) throw new Exception("番号を作っています。少し待ってからやり直してください");
                string plain;
                try { byte[] b = rsa.Decrypt(secret, false); plain = Encoding.UTF8.GetString(b, 0, b.Length); }
                catch (Exception) { plain = ""; }
                int tab = plain.IndexOf('\t');
                code = tab > 0 ? plain.Substring(0, tab) : "";
                key = tab > 0 ? plain.Substring(tab + 1) : "";
                if (code != Code)
                {
                    misses++;
                    Agent.Log("ペアリングの番号が違います (" + misses + " 回目) " + pc);
                    if (misses >= 5)
                    {
                        Thread t = new Thread(new ThreadStart(NewKey)); t.IsBackground = true; t.Start();
                        throw new Exception("番号を 5 回違えたので、番号を作り直しました。端末の新しい番号でやり直してください");
                    }
                    Thread.Sleep(1000);
                    throw new Exception("番号が違います。端末の画面の番号を打ってください");
                }
                if (key.Length < 8) throw new Exception("鍵が短すぎます（PC の agent.ini の key= を確かめてください）");
            }
            agent.SaveKey(key);
            agent.Note("ペアリングしました " + pc);
        }

        // スキャンした文字（端末のスキャナー、シミュレーターでは sim_scan.txt）
        public void OnScan(string data)
        {
            if (stopped) return;
            if (data.Trim().StartsWith("BHTSETUP:"))
            {
                SetupQr sq = SetupQr.Parse(data);
                if (sq == null)
                {
                    WifiState = "セットアップ用 QR が読めません（作り直してください）";
                    agent.Changed2();
                    return;
                }
                agent.Note("セットアップ用 QR を読みました" + (sq.Wifi != null ? ": " + sq.Wifi.Ssid : ""));
                Thread st = new Thread(new ThreadStart(delegate
                {
                    if (sq.Wifi != null && !Connect(sq.Wifi)) return;
                    if (!Agent.HasNetwork()) { WifiState = "Wi-Fi につながっていません"; agent.Changed2(); return; }
                    LinkToPc(sq);
                }));
                st.IsBackground = true;
                st.Start();
                return;
            }
            WifiQr q = WifiQr.Parse(data);
            if (q == null)
            {
                Agent.Log("Wi-Fi の QR ではありません: " + (data.Length > 40 ? data.Substring(0, 40) + "…" : data));
                WifiState = "Wi-Fi の QR ではありません";
                agent.Changed2();
                return;
            }
            agent.Note("Wi-Fi の QR を読みました: " + q.Ssid);
            Thread t = new Thread(new ThreadStart(delegate { Connect(q); })); t.IsBackground = true; t.Start();
        }

        // Wi-Fi につなぐ。つながれば true
        bool Connect(WifiQr q)
        {
            WifiState = q.Ssid + " につないでいます";
            agent.Changed2();
            try
            {
                // WPA は WPA2-PSK (AES) でつなぎ、30 秒つながらなければ WPA-PSK (TKIP) でもう一度
                for (int round = 0; round < 2 && !stopped; round++)
                {
                    if (round == 1 && q.Type != "WPA") break;
                    Wifi.Apply(q, round == 0);
                    for (int i = 0; i < 30 && !stopped; i++)
                    {
                        Thread.Sleep(1000);
                        if (Agent.HasNetwork())
                        {
                            WifiState = q.Ssid + " につながりました";
                            agent.Note("Wi-Fi " + q.Ssid + " " + string.Join(",", Agent.Addresses()));
                            return true;
                        }
                    }
                    if (round == 0 && q.Type == "WPA") Agent.Log("WPA2 でつながらないので WPA でやり直します");
                }
                WifiState = q.Ssid + " につながりません（パスワード・電波を確かめてもう一度）";
                agent.Note("Wi-Fi " + q.Ssid + " につながりません");
            }
            catch (Exception e)
            {
                WifiState = "Wi-Fi を設定できません: " + e.Message;
                Agent.Log("Wi-Fi の設定に失敗: " + e.ToString());
                agent.Changed2();
            }
            return false;
        }

        // ---------------------------------------------------------------- セットアップ用 QR: PC につないで鍵をもらう
        //   PC → 端末: "BHTSETUP 1 <PC の乱数>\n"
        //   端末 → PC: "HELLO <id>\t<名前>\t<版>\t<modulus>\t<exponent>\t<端末の乱数>\t<HMAC(合言葉, PC の乱数|id|modulus|exponent|端末の乱数)>\n"
        //   PC → 端末: "KEY <暗号にした鍵 (base64)>\t<HMAC(合言葉, 端末の乱数|暗号)>\n"   か   "ERR <理由>\n"
        //   端末 → PC: "OK\n" か "ERR <理由>\n"
        void LinkToPc(SetupQr sq)
        {
            WifiState = "PC (" + sq.Host + ") につないでいます";
            agent.Changed2();
            for (int tries = 0; tries < 20 && !stopped; tries++)
            {
                while (rsa == null && !stopped) Thread.Sleep(300);   // 鍵の組を作り終えるまで待つ
                System.Net.Sockets.TcpClient c = null;
                try
                {
                    c = new System.Net.Sockets.TcpClient(sq.Host, sq.Port);
                    System.Net.Sockets.NetworkStream ns = c.GetStream();
                    string[] hello = ReadLine(ns).Split(' ');
                    if (hello.Length < 3 || hello[0] != "BHTSETUP") throw new Exception("PC の応答が違います");
                    RSAParameters p;
                    lock (this) p = rsa.ExportParameters(false);
                    string mod = Convert.ToBase64String(p.Modulus), exp = Convert.ToBase64String(p.Exponent);
                    string myNonce = Guid.NewGuid().ToString("N");
                    string mac = Hmac(sq.Token, hello[2] + "|" + agent.Id + "|" + mod + "|" + exp + "|" + myNonce);
                    WriteLine(ns, "HELLO " + agent.Id + "\t" + System.Net.Dns.GetHostName() + "\t" + Agent.Version + "\t" + mod + "\t" + exp + "\t" + myNonce + "\t" + mac);
                    string ans = ReadLine(ns);
                    if (ans.StartsWith("ERR ")) throw new LinkRefused(ans.Substring(4));
                    if (!ans.StartsWith("KEY ")) throw new Exception("PC の応答が違います");
                    string[] kv = ans.Substring(4).Split('\t');
                    if (kv.Length != 2 || kv[1] != Hmac(sq.Token, myNonce + "|" + kv[0]))
                    {
                        WriteLine(ns, "ERR 合言葉が合いません");
                        throw new LinkRefused("PC が合言葉を知りません（別の PC かもしれません）");
                    }
                    string key;
                    lock (this) { byte[] b = rsa.Decrypt(Convert.FromBase64String(kv[0]), false); key = Encoding.UTF8.GetString(b, 0, b.Length); }
                    if (key.Length < 8) throw new LinkRefused("鍵が短すぎます");
                    WriteLine(ns, "OK");
                    agent.SaveKey(key);
                    agent.Note("セットアップ用 QR で設定しました " + sq.Host);
                    return;
                }
                catch (LinkRefused e)
                {
                    WifiState = "設定できません: " + e.Message;
                    Agent.Log("セットアップ: " + e.Message);
                    agent.Changed2();
                    return;
                }
                catch (Exception e)
                {
                    // DHCP の直後は PC に届かないことがあるので、しばらくやり直す
                    WifiState = "PC (" + sq.Host + ") につながりません。やり直しています (" + (tries + 1) + ")";
                    Agent.Log("セットアップ: PC につながりません: " + e.Message);
                    agent.Changed2();
                    Thread.Sleep(3000);
                }
                finally { if (c != null) try { c.Close(); } catch { } }
            }
            WifiState = "PC (" + sq.Host + ") につながりません。setup-qr が動いているか確かめて、もう一度 QR を読んでください";
            agent.Changed2();
        }

        class LinkRefused : Exception { public LinkRefused(string m) : base(m) { } }

        static string ReadLine(Stream s)
        {
            MemoryStream ms = new MemoryStream();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) throw new Exception("PC が切りました");
                if (b == '\n') break;
                if (ms.Length > 8192) throw new Exception("行が長すぎます");
                ms.WriteByte((byte)b);
            }
            return Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length).TrimEnd('\r');
        }

        static void WriteLine(Stream s, string line)
        {
            byte[] b = Encoding.UTF8.GetBytes(line + "\n");
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        // HMAC-SHA1 (CF に HMACSHA1 があるか分からないので、SHA-1 から組み立てる)。16 進で返す
        public static string Hmac(string key, string msg)
        {
            SHA1Managed sha = new SHA1Managed();
            byte[] k = Encoding.UTF8.GetBytes(key);
            if (k.Length > 64) k = sha.ComputeHash(k);
            byte[] ipad = new byte[64], opad = new byte[64];
            for (int i = 0; i < 64; i++)
            {
                byte kb = i < k.Length ? k[i] : (byte)0;
                ipad[i] = (byte)(kb ^ 0x36);
                opad[i] = (byte)(kb ^ 0x5c);
            }
            byte[] m = Encoding.UTF8.GetBytes(msg);
            byte[] inner = new byte[64 + m.Length];
            Array.Copy(ipad, inner, 64);
            Array.Copy(m, 0, inner, 64, m.Length);
            byte[] ih = sha.ComputeHash(inner);
            byte[] outer = new byte[64 + ih.Length];
            Array.Copy(opad, outer, 64);
            Array.Copy(ih, 0, outer, 64, ih.Length);
            byte[] h = sha.ComputeHash(outer);
            StringBuilder sb = new StringBuilder();
            foreach (byte x in h) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        // ---------------------------------------------------------------- microSD からの自己インストール
        // \Flash の外（\Storage Card など）から起動されたら、exe と DLL（あれば agent.ini も）を \Flash に写して
        // そちらを起動する。true を返したら呼んだ側は終わる
        public static bool SelfInstall()
        {
            if (!Native.IsDevice) return false;
            string dest = @"\Flash";
            if (Agent.Dir.ToLower().StartsWith(dest.ToLower())) return false;
            string target = Path.Combine(dest, "BHTAgent.exe");
            try
            {
                foreach (string name in new string[] { "BHTAgent.exe", "DNWA.BHT1200CL.dll", "DNWA.Exception.dll", "agent.ini" })
                {
                    string src = Path.Combine(Agent.Dir, name);
                    if (!File.Exists(src)) continue;
                    if (name == "agent.ini" && File.Exists(Path.Combine(dest, name))) continue;   // 今の鍵は消さない
                    File.Copy(src, Path.Combine(dest, name), true);
                }
            }
            catch (Exception e)
            {
                // \Flash のエージェントが動いている (exe が使用中) ならそちらに任せる
                if (File.Exists(target)) return false;
                System.Windows.Forms.MessageBox.Show("\\Flash に入れられません: " + e.Message, "BHT リモート");
                return true;
            }
            System.Diagnostics.ProcessStartInfo si = new System.Diagnostics.ProcessStartInfo(target, "");
            si.UseShellExecute = true;
            System.Diagnostics.Process.Start(si);
            return true;
        }
    }

    // ---------------------------------------------------------------- セットアップ用 QR
    // BHTSETUP:1;S:<SSID>;T:WPA;P:<パスワード>;H:<PC>;O:<ポート>;K:<合言葉>;;  (\ ; , : " は \ で逃がす)
    class SetupQr
    {
        public WifiQr Wifi;     // S がなければ null (Wi-Fi はそのまま)
        public string Host = "", Token = "";
        public int Port;

        public static SetupQr Parse(string s)
        {
            s = s.Trim();
            if (!s.StartsWith("BHTSETUP:1;")) return null;
            System.Collections.Generic.Dictionary<string, string> f = WifiQr.Fields(s, 11);
            SetupQr q = new SetupQr();
            string v;
            if (f.TryGetValue("H", out v)) q.Host = v;
            if (f.TryGetValue("K", out v)) q.Token = v;
            if (f.TryGetValue("O", out v)) { try { q.Port = int.Parse(v); } catch { q.Port = 0; } }
            if (q.Host.Length == 0 || q.Token.Length < 12 || q.Port <= 0 || q.Port > 65535) return null;
            if (f.ContainsKey("S"))
            {
                q.Wifi = WifiQr.FromFields(f);
                if (q.Wifi == null) return null;
            }
            return q;
        }
    }

    // ---------------------------------------------------------------- Wi-Fi の QR
    // WIFI:T:WPA;S:<SSID>;P:<パスワード>;H:true;;  (\ ; , : " は \ で逃がす)。T は WPA / WEP / nopass
    class WifiQr
    {
        public string Ssid = "", Password = "", Type = "WPA";

        public static WifiQr Parse(string s)
        {
            if (s == null) return null;
            s = s.Trim();
            if (!s.StartsWith("WIFI:")) return null;
            return FromFields(Fields(s, 5));
        }

        public static WifiQr FromFields(System.Collections.Generic.Dictionary<string, string> f)
        {
            WifiQr q = new WifiQr();
            string v;
            if (f.TryGetValue("S", out v)) q.Ssid = v;
            if (f.TryGetValue("P", out v)) q.Password = v;
            bool typeGiven = f.TryGetValue("T", out v);
            if (typeGiven) q.Type = v.ToUpper();
            if (!typeGiven && q.Password.Length == 0) q.Type = "NOPASS";
            if (q.Type == "WPA2") q.Type = "WPA";
            if (q.Ssid.Length == 0 || q.Ssid.Length > 32) return null;
            if (q.Type == "WPA" && (q.Password.Length < 8 || q.Password.Length > 63)) return null;
            if (q.Type != "WPA" && q.Type != "WEP" && q.Type != "NOPASS") return null;
            return q;
        }

        // "K:v;K:v;;" を読む (i から)
        public static System.Collections.Generic.Dictionary<string, string> Fields(string s, int i)
        {
            System.Collections.Generic.Dictionary<string, string> f = new System.Collections.Generic.Dictionary<string, string>();
            while (i < s.Length)
            {
                int colon = s.IndexOf(':', i);
                if (colon < 0) break;
                string k = s.Substring(i, colon - i);
                StringBuilder v = new StringBuilder();
                int j = colon + 1;
                for (; j < s.Length; j++)
                {
                    char c = s[j];
                    if (c == '\\' && j + 1 < s.Length) { v.Append(s[++j]); continue; }
                    if (c == ';') break;
                    v.Append(c);
                }
                f[k] = v.ToString();
                i = j + 1;
                if (i < s.Length && s[i] == ';') break;
            }
            return f;
        }
    }

    // ---------------------------------------------------------------- 端末の Wi-Fi とスキャナー
    static class Wifi
    {
#if !DESKTOP
        static Scanner scanner;
        static Setup target;
        static RF rf;

        public static void StartScanner(Setup s)
        {
            target = s;
            try
            {
                scanner = new Scanner();
                scanner.OnDone += new EventHandler(OnDone);
                scanner.RdMode = "M";
                scanner.RdType = "Q";
                scanner.PortOpen = true;
            }
            catch (Exception e)
            {
                Agent.Log("スキャナーを開けません: " + e.Message);
                s.WifiState = "スキャナーを開けません";
                scanner = null;
            }
        }

        public static void StopScanner()
        {
            Scanner s = scanner;
            scanner = null;
            if (s == null) return;
            try { s.OnDone -= new EventHandler(OnDone); } catch { }
            try { if (s.PortOpen) s.PortOpen = false; } catch { }
            try { s.Dispose(); } catch { }
        }

        static void OnDone(object sender, EventArgs e)
        {
            Scanner s = scanner;
            if (s == null) return;
            string data;
            try { data = s.Input(Scanner.ALL_BUFFER); }
            catch (Exception ex) { Agent.Log("スキャンを読めません: " + ex.Message); return; }
            Setup t = target;
            if (t != null && data != null) t.OnScan(data);
        }

        // 起動時に無線を開く。DNWA の RF は開いたプロセスが終わると閉じるので、
        // エージェントを入れ替えたり再起動したりしたあと Wi-Fi が切れたままにならないようにする
        public static void Open()
        {
            try
            {
                if (rf == null) rf = new RF();
                if (!rf.Open) { rf.Open = true; Agent.Log("Wi-Fi を開きました"); }
            }
            catch (Exception e) { Agent.Log("Wi-Fi を開けません: " + e.Message); }
        }

        public static void Apply(WifiQr q, bool wpa2)
        {
            RF.Profile.Update();
            RF.Profile p = new RF.Profile(q.Ssid, RF.Profile.EN_INFRA_MODE.INFRASTRUCTURE);
            if (q.Type == "NOPASS")
            {
                p.Authentication = RF.Profile.EN_AUTHENTICATION.OPEN;
                p.Encryption = RF.Profile.EN_ENCRYPTION.DISABLE;
            }
            else if (q.Type == "WEP")
            {
                p.Authentication = RF.Profile.EN_AUTHENTICATION.OPEN;
                p.Encryption = RF.Profile.EN_ENCRYPTION.WEP;
                p.WepKey = q.Password;
                p.KeyIndex = 1;
            }
            else
            {
                p.Authentication = wpa2 ? RF.Profile.EN_AUTHENTICATION.WPA2PSK : RF.Profile.EN_AUTHENTICATION.WPAPSK;
                p.Encryption = wpa2 ? RF.Profile.EN_ENCRYPTION.AES : RF.Profile.EN_ENCRYPTION.TKIP;
                p.EAP8021x = RF.Profile.EN_EAP8021X.DISABLE;
                p.PreSharedKey = q.Password;
            }
            RF.Profile.Commit();
            if (rf == null) rf = new RF();
            rf.Open = true;
            Agent.Log("Wi-Fi のプロファイル " + q.Ssid + " (" + (q.Type == "WPA" ? (wpa2 ? "WPA2-PSK" : "WPA-PSK") : q.Type) + ")");
        }
#else
        // シミュレーター: Dir に sim_scan.txt を置くと、その中身をスキャンしたことにする
        static Setup target;
        static Thread watcher;

        public static void StartScanner(Setup s)
        {
            target = s;
            if (watcher != null) return;
            watcher = new Thread(new ThreadStart(delegate
            {
                string f = Path.Combine(Agent.Dir, "sim_scan.txt");
                while (true)
                {
                    Thread.Sleep(500);
                    try
                    {
                        if (!File.Exists(f)) continue;
                        string d = Agent.ReadText(f).Trim();
                        File.Delete(f);
                        Setup t = target;
                        if (t != null) t.OnScan(d);
                    }
                    catch { }
                }
            }));
            watcher.IsBackground = true;
            watcher.Start();
        }

        public static void StopScanner() { target = null; }

        public static void Open() { }

        public static void Apply(WifiQr q, bool wpa2)
        {
            Agent.Log("（シミュレーター）Wi-Fi " + q.Ssid + " " + q.Type + (wpa2 ? " WPA2" : " WPA") + " pass=" + q.Password.Length + "文字");
        }
#endif
    }
}
