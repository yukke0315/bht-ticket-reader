// app/src/Direct.cs (端末から受付 API を直接呼ぶ部分) を PC で動かすための小さな入口。tests/direct_check.py から使う。
//   DirectCheck.exe <api> <token> lookup <publicKey> <booth>
//   DirectCheck.exe <api> <token> seq start:<key>:<booth>:<people>[:<lane>] lookup:<key>:<booth> ...
//   DirectCheck.exe <api> <token> callinfo <booth>  /  call <booth>  /  list <booth>  /  callid <booth> <id>
//   DirectCheck.exe <api> <token> restore <booth> <id> <1=すぐ呼ぶ 2=先頭 3=最後>  /  end <booth> <id>
//   DirectCheck.exe <api> <token> print <id> [<terminal>]  /  printjob <job>  /  issue <booth> <people> [<terminal>]
//   DirectCheck.exe <api> <token> start  <publicKey> <booth> <people> [<publicKey> <booth> <people> ...]
//     (開始をいくつも渡すと同じプロセスで順に流す。応答は "----" の行で区切る。端末と同じく再送の記憶が残る)
// 応答 (key=value 行) をそのまま出す。本番に届かないときは "error=<説明>"。
using System;

namespace TicketReader
{
    public static class Log
    {
        public static void Write(string s) { Console.Error.WriteLine("log: " + s); }
    }

    public static class DirectCheck
    {
        public static int Main(string[] a)
        {
            try
            {
                if (a[2] == "seq")   // start:<key>:<booth>:<people> と lookup:<key>:<booth> を同じプロセスで順に
                {
                    for (int i = 3; i < a.Length; i++)
                    {
                        if (i > 3) Console.Write("----\n");
                        string[] p = a[i].Split(':');
                        Kiosk k = new Kiosk(a[0], a[1], 8000);
                        Console.Write(p[0] == "start" ? Direct.Start(k, p[1], p[2], int.Parse(p[3]), p.Length > 4 ? int.Parse(p[4]) : 0) : Direct.Lookup(k, p[1], p[2]));
                    }
                    return 0;
                }
                if (a[2] == "issue") { Console.Write(Direct.Issue(new Kiosk(a[0], a[1], 8000), a[3], int.Parse(a[4]), a.Length > 5 ? a[5] : "")); return 0; }
                if (a[2] == "print") { Console.Write(Direct.Print(new Kiosk(a[0], a[1], 8000), a[3], a.Length > 4 ? a[4] : "")); return 0; }
                if (a[2] == "printjob") { Console.Write(Direct.PrintJob(new Kiosk(a[0], a[1], 8000), a[3])); return 0; }
                if (a[2] == "end") { Console.Write(Direct.EndId(new Kiosk(a[0], a[1], 8000), a[3], a[4])); return 0; }
                if (a[2] == "restore") { Console.Write(Direct.Restore(new Kiosk(a[0], a[1], 8000), a[3], a[4], Direct.RestorePosition(int.Parse(a[5])))); return 0; }
                if (a[2] == "callid") { Console.Write(Direct.CallId(new Kiosk(a[0], a[1], 8000), a[3], a[4])); return 0; }
                if (a[2] == "list") { Console.Write(Direct.WaitList(new Kiosk(a[0], a[1], 8000), a[3])); return 0; }
                if (a[2] == "callinfo" || a[2] == "call")
                {
                    Kiosk k = new Kiosk(a[0], a[1], 8000);
                    Console.Write(a[2] == "call" ? Direct.Call(k, a[3]) : Direct.CallInfo(k, a[3]));
                    return 0;
                }
                if (a[2] != "start")
                {
                    Console.Write(Direct.Lookup(new Kiosk(a[0], a[1], 8000), a[3], a[4]));
                    return 0;
                }
                for (int i = 3; i + 2 < a.Length; i += 3)
                {
                    if (i > 3) Console.Write("----\n");
                    Console.Write(Direct.Start(new Kiosk(a[0], a[1], 8000), a[i], a[i + 1], int.Parse(a[i + 2])));
                }
                return 0;
            }
            catch (UpstreamException ex)
            {
                Console.Write("error=" + ex.Message + "\n");
                return 2;
            }
        }
    }
}
