// 遠隔管理エージェント本体（TCP 5050 で待ち受け、UDP 5051 で居場所を知らせる）
//
// 通信のしかた（すべて同じ形）
//   接続直後  端末 → PC : "BHTAGENT 1 <乱数>\n"
//   認証      PC → 端末 : "AUTH <SHA1(キー + 乱数) の16進>\n"     → "OK 0\n" か "ERR n\n<理由>"
//   要求      PC → 端末 : "<コマンド> <バイト数>\n" + 中身
//   応答      端末 → PC : "OK <バイト数>\n" + 中身  /  "ERR <バイト数>\n" + 理由(UTF-8)
//   文字の引数は UTF-8 でタブ区切り。put は「パス + \0 + ファイルの中身」。
// 鍵 (agent.ini) がまだない端末は初期設定 (Setup.cs) になり、あいさつが "BHTAGENT 1 <乱数> PAIR" になる。
//   このときは AUTH なしで pairkey (公開鍵をもらう) と pair (暗号にした「番号 \t 鍵」を送る) だけを受け付ける。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BhtAgent
{
    class Agent
    {
        public const string Version = "1.2.1";
        public const int Port = 5050;

        public static string Dir;          // exe のあるフォルダ
        public static string ExePath;

        public string Key = "";
        public bool Paired { get { return Key.Length >= 8; } }
        public Setup Setup;                 // 初期設定中 (鍵がない) のとき
        public EventHandler OnUi;           // 画面のスレッドで動かす (スキャナーは画面のスレッドで開く)
        public string LastPc = "（まだ接続なし）";
        public bool StartupEnabled;

        // 画面への通知（状態が変わった、操作を受け付けた）
        public event EventHandler Changed;
        public string Status = "待受中";
        public readonly List<string> Ops = new List<string>();

        TcpListener listener;
        volatile bool stopping;
        int sessions;

        static Agent()
        {
            string cb = Assembly.GetExecutingAssembly().GetName().CodeBase;
            if (cb.StartsWith("file:")) cb = new Uri(cb).LocalPath;
            ExePath = cb;
            Dir = Path.GetDirectoryName(cb);
        }

        // ---------------------------------------------------------------- 起動と設定
        public void LoadConfig()
        {
            if (Clock == null) Clock = new Clock(this);
            // agent.ini (鍵) がなければ初期設定から始める (PC とペアリングして鍵を受け取る)
            string ini = Path.Combine(Dir, "agent.ini");
            if (File.Exists(ini))
            {
                using (StreamReader r = new StreamReader(ini, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        int eq = line.IndexOf('=');
                        if (eq < 0) continue;
                        string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                        if (k == "key") Key = v;
                        else if (k == "time_sync") Clock.Enabled = v != "0";
                        else if (k == "time_server") Clock.Servers = v.Length > 0 ? v.Split(',') : new string[0];
                        else if (k == "time_url") Clock.Url = v;
                        else if (k == "time_zone") Clock.ZoneHours = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                if (!Paired) { Log("agent.ini の key が短すぎるので、初期設定から始めます"); Key = ""; }
            }

            // 端末ごとの固定 ID（3 台ともホスト名が同じなので、これで見分ける）
            string idFile = Path.Combine(Dir, "agent.id");
            if (File.Exists(idFile)) Id = ReadText(idFile).Trim();
            if (Id.Length == 0)
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8);
                WriteBytes(idFile, Encoding.ASCII.GetBytes(Id));
            }
        }

        public string Id = "";
        public Clock Clock;

        // \Flash\Startup にショートカットを置き、リセット後も自動で立ち上がるようにする
        public void InstallStartup()
        {
            if (!Native.IsDevice) return;
            try
            {
                string dir = @"\Flash\Startup";
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string target = ExePath.IndexOf(' ') >= 0 ? "\"" + ExePath + "\"" : ExePath;
                string body = target.Length + "#" + target;
                string lnk = Path.Combine(dir, "BHTAgent.lnk");
                bool same = File.Exists(lnk) && ReadText(lnk) == body;
                if (!same) WriteBytes(lnk, Encoding.ASCII.GetBytes(body));
                StartupEnabled = true;
            }
            catch (Exception e) { Log("自動起動の登録に失敗: " + e.Message); }
        }

        bool started;

        public void Start()
        {
            if (started) return;
            started = true;
            Thread t = new Thread(new ThreadStart(AcceptLoop)); t.IsBackground = true; t.Start();
            Thread u = new Thread(new ThreadStart(DiscoveryLoop)); u.IsBackground = true; u.Start();
            Thread k = new Thread(new ThreadStart(AwakeLoop)); k.IsBackground = true; k.Start();
            Log("起動 v" + Version + " " + string.Join(", ", Addresses()) + ":" + Port + (Paired ? "" : " (初期設定)"));
            if (!Paired) BeginSetup();
            else try { Wifi.Open(); } catch (Exception e) { Log("Wi-Fi を開けません (DNWA の DLL がない?): " + e.Message); }   // 初期設定中は Setup が開く
            Clock.Start();
        }

        // ---------------------------------------------------------------- 初期設定 (Setup.cs)
        public void BeginSetup()
        {
            lock (this) { if (Setup != null) return; Setup = new Setup(this); Status = "初期設定"; }
            Setup s = Setup;
            EventHandler go = delegate { s.Begin(); };
            if (OnUi != null) OnUi(go, EventArgs.Empty); else go(this, EventArgs.Empty);
            Fire();
        }

        // ペアリングで鍵を受け取った: agent.ini に書き、普通の待ち受けにする
        public void SaveKey(string key)
        {
            WriteBytes(Path.Combine(Dir, "agent.ini"), Encoding.UTF8.GetBytes("key=" + key + "\r\n"));
            Setup s;
            lock (this) { Key = key; s = Setup; Setup = null; Status = sessions > 0 ? "接続中" : "待受中"; }
            if (s != null)
            {
                EventHandler stop = delegate { s.End(); };
                if (OnUi != null) OnUi(stop, EventArgs.Empty); else stop(this, EventArgs.Empty);
            }
            Fire();
        }

        // 鍵を捨てて初期設定に戻る (PC の unpair。agent.ini は agent.ini.old に残す)
        public void Forget()
        {
            string ini = Path.Combine(Dir, "agent.ini");
            try
            {
                string old = ini + ".old";
                if (File.Exists(old)) File.Delete(old);
                if (File.Exists(ini)) File.Move(ini, old);
            }
            catch (Exception e) { Log("agent.ini を退避できません: " + e.Message); }
            lock (this) { Key = ""; }
            BeginSetup();
        }

        public void Changed2() { Fire(); }

        public void Stop()
        {
            stopping = true;
            try { if (listener != null) listener.Stop(); } catch { }
            Log("停止");
        }

        public static string[] Addresses()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (IPAddress a in Dns.GetHostEntry(Dns.GetHostName()).AddressList)
                    if (a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)) list.Add(a.ToString());
            }
            catch { }
            if (list.Count == 0) list.Add("（アドレスなし）");
            return list.ToArray();
        }

        // DHCP でアドレスをもらえているか (169.254 は自分で付けたアドレスなので数えない)
        public static bool HasNetwork()
        {
            foreach (string a in Addresses())
                if (a.Length > 0 && char.IsDigit(a[0]) && !a.StartsWith("169.254.")) return true;
            return false;
        }

        // クレードルに載っている間はスタンバイに入らないようにして、いつでも接続できるようにする
        void AwakeLoop()
        {
            while (!stopping)
            {
                try
                {
                    bool ac; int pct;
                    Native.Power(out ac, out pct);
                    if (ac) Native.KeepAwake();
                }
                catch { }
                Thread.Sleep(20000);
            }
        }

        // ---------------------------------------------------------------- 待ち受け
        void AcceptLoop()
        {
            while (!stopping)
            {
                try
                {
                    listener = new TcpListener(IPAddress.Any, Port);
                    listener.Start();
                    while (!stopping)
                    {
                        TcpClient c = listener.AcceptTcpClient();
                        Thread t = new Thread(new ThreadStart(new Session(this, c).Run));
                        t.IsBackground = true;
                        t.Start();
                    }
                }
                catch (Exception e)
                {
                    if (stopping) return;
                    Log("待ち受けをやり直します: " + e.Message);
                    try { listener.Stop(); } catch { }
                    Thread.Sleep(3000);   // スタンバイ復帰やネットワーク切替のあと
                }
            }
        }

        // PC からの "BHTAGENT?" に名前とバージョンを返す（DHCP でアドレスが変わっても見つけられる）
        void DiscoveryLoop()
        {
            while (!stopping)
            {
                Socket s = null;
                try
                {
                    s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    s.Bind(new IPEndPoint(IPAddress.Any, Port + 1));   // UDP 5051
                    byte[] buf = new byte[256];
                    while (!stopping)
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int n = s.ReceiveFrom(buf, ref from);
                        if (Encoding.ASCII.GetString(buf, 0, n).StartsWith("BHTAGENT?"))
                        {
                            byte[] reply = Encoding.UTF8.GetBytes("BHTAGENT " + Dns.GetHostName() + " " + Version + " " + Id + (Paired ? "" : " PAIR"));
                            s.SendTo(reply, from);
                        }
                    }
                }
                catch
                {
                    if (stopping) return;
                    Thread.Sleep(3000);
                }
                finally { if (s != null) try { s.Close(); } catch { } }
            }
        }

        public void SessionStarted(string pc)
        {
            lock (this) { sessions++; LastPc = pc; Status = "接続中"; }
            Note("接続 " + pc);
        }

        public void SessionEnded()
        {
            lock (this) { sessions--; if (sessions <= 0) { sessions = 0; Status = Paired ? "待受中" : "初期設定"; } }
            Fire();
        }

        public void Note(string op)
        {
            lock (Ops)
            {
                Ops.Insert(0, DateTime.Now.ToString("HH:mm:ss") + "  " + op);
                if (Ops.Count > 50) Ops.RemoveAt(Ops.Count - 1);
            }
            Log(op);
            Fire();
        }

        void Fire() { EventHandler h = Changed; if (h != null) try { h(this, EventArgs.Empty); } catch { } }

        // ---------------------------------------------------------------- ログ
        static readonly object logLock = new object();
        public static void Log(string s)
        {
            lock (logLock)
            {
                try
                {
                    string path = Path.Combine(Dir, "agent.log");
                    if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                    {
                        string old = path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    using (StreamWriter w = new StreamWriter(path, true, Encoding.UTF8))
                        w.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + s);
                }
                catch { }
            }
        }

        // ---------------------------------------------------------------- ファイル補助 (CF には ReadAllBytes 等がない)
        public static byte[] ReadBytes(string path)
        {
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] b = new byte[f.Length];
                int got = 0;
                while (got < b.Length) { int n = f.Read(b, got, b.Length - got); if (n <= 0) break; got += n; }
                return b;
            }
        }

        public static void WriteBytes(string path, byte[] data) { WriteBytes(path, data, 0, data.Length); }

        public static void WriteBytes(string path, byte[] data, int off, int len)
        {
            string d = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(d) && !Directory.Exists(d)) Directory.CreateDirectory(d);
            using (FileStream f = new FileStream(path, FileMode.Create, FileAccess.Write))
                f.Write(data, off, len);
        }

        public static string ReadText(string path) { byte[] b = ReadBytes(path); return Encoding.UTF8.GetString(b, 0, b.Length); }

        public static string Sha1Hex(string s)
        {
            byte[] h = new SHA1Managed().ComputeHash(Encoding.UTF8.GetBytes(s));
            StringBuilder sb = new StringBuilder();
            foreach (byte b in h) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    // ---------------------------------------------------------------- 1 本の接続
    class Session
    {
        readonly Agent agent;
        readonly TcpClient client;
        NetworkStream net;
        string pc = "?";

        public Session(Agent a, TcpClient c) { agent = a; client = c; }

        public void Run()
        {
            bool authed = false;
            try
            {
                net = client.GetStream();
                try { pc = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString(); } catch { }
                string nonce = Guid.NewGuid().ToString("N");
                if (!agent.Paired) { PairSession(nonce); return; }
                WriteLine("BHTAGENT 1 " + nonce);
                string auth = ReadLine();
                if (auth == null || auth != "AUTH " + Agent.Sha1Hex(agent.Key + nonce))
                {
                    Reply(false, Encoding.UTF8.GetBytes("認証に失敗しました"));
                    Agent.Log("認証失敗 " + pc);
                    return;
                }
                Reply(true, new byte[0]);
                authed = true;
                agent.SessionStarted(pc);

                while (true)
                {
                    string head = ReadLine();
                    if (head == null) break;
                    int sp = head.LastIndexOf(' ');
                    if (sp <= 0) { Reply(false, Encoding.UTF8.GetBytes("要求の形が違います")); break; }
                    string cmd = head.Substring(0, sp);
                    int len = int.Parse(head.Substring(sp + 1));
                    byte[] body = ReadExact(len);
                    byte[] result;
                    bool exitAfter = false;
                    try
                    {
                        result = Commands.Run(agent, cmd, body, ref exitAfter);
                    }
                    catch (Exception e)
                    {
                        Reply(false, Encoding.UTF8.GetBytes(e.Message));
                        continue;
                    }
                    Reply(true, result);
                    if (exitAfter) { net.Flush(); Thread.Sleep(300); Program.Quit(); return; }
                }
            }
            catch (Exception e) { Agent.Log("接続エラー " + pc + ": " + e.Message); }
            finally
            {
                try { client.Close(); } catch { }
                if (authed) agent.SessionEnded();
            }
        }

        // 鍵がない端末: pairkey と pair だけを受け付ける
        void PairSession(string nonce)
        {
            WriteLine("BHTAGENT 1 " + nonce + " PAIR");
            while (true)
            {
                string head = ReadLine();
                if (head == null) return;
                int sp = head.LastIndexOf(' ');
                if (sp <= 0) { Reply(false, Encoding.UTF8.GetBytes("要求の形が違います")); return; }
                string cmd = head.Substring(0, sp);
                byte[] body = ReadExact(int.Parse(head.Substring(sp + 1)));
                Setup s = agent.Setup;
                try
                {
                    if (s == null) throw new Exception("もうペアリングしています。bhtctl.py scan で探してください");
                    if (cmd == "pairkey") { Reply(true, s.PublicKey()); continue; }
                    if (cmd == "pair")
                    {
                        s.Pair(body, pc);
                        Reply(true, Encoding.UTF8.GetBytes(agent.Id + "\t" + Dns.GetHostName() + "\t" + Agent.Version));
                        return;
                    }
                    throw new Exception("ペアリングしていません。PC で bhtctl.py pair を実行してください");
                }
                catch (Exception e) { Reply(false, Encoding.UTF8.GetBytes(e.Message)); }
            }
        }

        string ReadLine()
        {
            MemoryStream ms = new MemoryStream();
            while (true)
            {
                int b = net.ReadByte();
                if (b < 0) return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length);
                if (b == '\n') break;
                if (ms.Length > 4096) throw new Exception("行が長すぎます");
                ms.WriteByte((byte)b);
            }
            return Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length).TrimEnd('\r');
        }

        byte[] ReadExact(int n)
        {
            if (n < 0 || n > 64 * 1024 * 1024) throw new Exception("大きすぎます: " + n);
            byte[] b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = net.Read(b, got, n - got);
                if (r <= 0) throw new Exception("途中で切れました");
                got += r;
            }
            return b;
        }

        void WriteLine(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s + "\n");
            net.Write(b, 0, b.Length);
        }

        void Reply(bool ok, byte[] data)
        {
            WriteLine((ok ? "OK " : "ERR ") + data.Length);
            if (data.Length > 0) net.Write(data, 0, data.Length);
            net.Flush();
        }
    }

    // ---------------------------------------------------------------- コマンド
    static class Commands
    {
        static string[] Args(byte[] body)
        {
            return Encoding.UTF8.GetString(body, 0, body.Length).Split('\t');
        }

        static byte[] Text(string s) { return Encoding.UTF8.GetBytes(s); }

        public static byte[] Run(Agent agent, string cmd, byte[] body, ref bool exitAfter)
        {
            string[] a = Args(body);
            switch (cmd)
            {
                case "ping":
                    return Text("pong");

                case "info":
                {
                    bool ac; int pct; long tot, avail;
                    Native.Power(out ac, out pct);
                    Native.Memory(out tot, out avail);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("name\t" + Dns.GetHostName() + "\n");
                    sb.Append("agent\t" + Agent.Version + "\n");
                    sb.Append("id\t" + agent.Id + "\n");
                    sb.Append("os\t" + Environment.OSVersion.ToString() + "\n");
                    sb.Append("clr\t" + Environment.Version.ToString() + "\n");
                    sb.Append("ip\t" + string.Join(",", Agent.Addresses()) + "\n");
                    sb.Append("time\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n");
                    sb.Append("power\t" + (ac ? "AC" : "battery") + "\n");
                    sb.Append("battery\t" + (pct == 255 ? "?" : pct + "%") + "\n");
                    sb.Append("memory\t" + (avail / 1024) + "KB free / " + (tot / 1024) + "KB\n");
                    sb.Append("dir\t" + Agent.Dir + "\n");
                    sb.Append("startup\t" + (agent.StartupEnabled ? "yes" : "no") + "\n");
                    return Text(sb.ToString());
                }

                case "ls":
                {
                    string p = a[0].Length == 0 ? "\\" : a[0];
                    StringBuilder sb = new StringBuilder();
                    foreach (string d in Directory.GetDirectories(p))
                    {
                        DirectoryInfo di = new DirectoryInfo(d);
                        sb.Append("d\t-\t" + di.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "\t" + di.Name + "\n");
                    }
                    foreach (string f in Directory.GetFiles(p))
                    {
                        FileInfo fi = new FileInfo(f);
                        sb.Append("f\t" + fi.Length + "\t" + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "\t" + fi.Name + "\n");
                    }
                    agent.Note("ls " + p);
                    return Text(sb.ToString());
                }

                case "get":
                    agent.Note("get " + a[0]);
                    return Agent.ReadBytes(a[0]);

                case "put":
                {
                    int z = Array.IndexOf(body, (byte)0);
                    if (z < 0) throw new Exception("put の形が違います");
                    string path = Encoding.UTF8.GetString(body, 0, z);
                    Agent.WriteBytes(path, body, z + 1, body.Length - z - 1);
                    agent.Note("put " + path + " (" + (body.Length - z - 1) + "B)");
                    return Text("ok");
                }

                case "rm":
                    if (Directory.Exists(a[0])) Directory.Delete(a[0], a.Length > 1 && a[1] == "-r");
                    else if (File.Exists(a[0])) File.Delete(a[0]);
                    else throw new Exception("見つかりません: " + a[0]);
                    agent.Note("rm " + a[0]);
                    return Text("ok");

                case "mkdir":
                    Directory.CreateDirectory(a[0]);
                    agent.Note("mkdir " + a[0]);
                    return Text("ok");

                case "mv":
                    if (Directory.Exists(a[0])) Directory.Move(a[0], a[1]);
                    else
                    {
                        if (File.Exists(a[1])) File.Delete(a[1]);
                        File.Move(a[0], a[1]);
                    }
                    agent.Note("mv " + a[0] + " → " + a[1]);
                    return Text("ok");

                case "run":
                {
                    ProcessStartInfo si = new ProcessStartInfo(a[0], a.Length > 1 ? a[1] : "");
                    si.UseShellExecute = true;
                    Process p = Process.Start(si);
                    agent.Note("run " + Path.GetFileName(a[0]));
                    return Text(p == null ? "0" : p.Id.ToString());
                }

                case "ps":
                {
                    StringBuilder sb = new StringBuilder();
                    foreach (string[] p in Native.Processes()) sb.Append(p[0] + "\t" + p[1] + "\t" + p[2] + "\n");
                    agent.Note("ps");
                    return Text(sb.ToString());
                }

                case "kill":
                {
                    int killed = 0;
                    int pid;
                    if (TryInt(a[0], out pid)) { Native.Kill(pid); killed = 1; }
                    else
                    {
                        foreach (string[] p in Native.Processes())
                            if (string.Compare(p[1], a[0], true) == 0) { Native.Kill(int.Parse(p[0])); killed++; }
                        if (killed == 0) throw new Exception("動いていません: " + a[0]);
                    }
                    agent.Note("kill " + a[0]);
                    return Text(killed.ToString());
                }

                case "shot":
                    agent.Note("画面取得");
                    return Native.Screenshot();

                case "key":
                {
                    byte vk = (byte)ParseInt(a[0]);
                    int mode = a.Length > 1 ? (a[1] == "down" ? 1 : a[1] == "up" ? 2 : 0) : 0;
                    Native.Key(vk, mode);
                    agent.Note("key " + a[0]);
                    return Text("ok");
                }

                case "tap":
                    Native.Tap(int.Parse(a[0]), int.Parse(a[1]));
                    agent.Note("tap " + a[0] + "," + a[1]);
                    return Text("ok");

                case "type":
                    Native.TypeText(a[0]);
                    agent.Note("type (" + a[0].Length + "文字)");
                    return Text("ok");

                case "time":
                {
                    DateTime t = new DateTime(int.Parse(a[0]), int.Parse(a[1]), int.Parse(a[2]),
                                              int.Parse(a[3]), int.Parse(a[4]), int.Parse(a[5]));
                    Native.SetTime(t);
                    agent.Note("時刻合わせ " + t.ToString("HH:mm:ss"));
                    return Text(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                }

                case "log":
                {
                    int n = a[0].Length > 0 ? int.Parse(a[0]) : 50;
                    string path = Path.Combine(Agent.Dir, "agent.log");
                    if (!File.Exists(path)) return Text("");
                    string[] lines = Agent.ReadText(path).Split('\n');
                    int from = Math.Max(0, lines.Length - n - 1);
                    return Text(string.Join("\n", lines, from, lines.Length - from));
                }

                case "reboot":
                    agent.Note("再起動");
                    new Thread(new ThreadStart(delegate { Thread.Sleep(1000); Native.Reboot(); })).Start();
                    return Text("ok");

                case "update":
                {
                    // 新しい exe を置いて起動し、自分は終わる。新しい方が古い exe を差し替えて立ち上げ直す
                    string fresh = Path.Combine(Agent.Dir, "BHTAgent.new.exe");
                    Agent.WriteBytes(fresh, body);
                    agent.Note("更新 (" + body.Length + "B)");
                    ProcessStartInfo si = new ProcessStartInfo(fresh, "/replace \"" + Agent.ExePath + "\"");
                    si.UseShellExecute = true;
                    Process.Start(si);
                    exitAfter = true;
                    return Text("ok");
                }

                case "unpair":
                    // 鍵を捨てて初期設定に戻る (この接続のあとは、bhtctl.py pair でペアリングし直す)
                    agent.Note("ペアリングを解除");
                    new Thread(new ThreadStart(delegate { Thread.Sleep(500); agent.Forget(); })).Start();
                    return Text("ok");

                case "quit":
                    agent.Note("PC から停止");
                    exitAfter = true;
                    return Text("ok");
            }
            throw new Exception("知らないコマンドです: " + cmd);
        }

        static bool TryInt(string s, out int v)
        {
            v = 0;
            if (s.Length == 0) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            v = int.Parse(s);
            return true;
        }

        static int ParseInt(string s)
        {
            if (s.StartsWith("0x") || s.StartsWith("0X")) return int.Parse(s.Substring(2), System.Globalization.NumberStyles.HexNumber);
            return int.Parse(s);
        }
    }
}
