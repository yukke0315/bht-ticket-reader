using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace BhtAgent
{
    static class Program
    {
        const string MutexName = "BHTAgent_single";
        const string ShowEvent = "BHTAgent_show";
        static AgentForm form;

        [MTAThread]
        static void Main(string[] args)
        {
            // 更新: BHTAgent.new.exe /replace "<元の exe>" として呼ばれる
            if (args.Length >= 2 && args[0] == "/replace")
            {
                Replace(args[1]);
                return;
            }

            // microSD などから起動されたら \Flash に入れてそちらを立ち上げる (Setup.cs)
            if (Setup.SelfInstall()) return;

            if (!Native.FirstInstance(MutexName))
            {
                // すでに動いている → そちらの画面を出して終わる
                IntPtr ev = Native.NamedEvent(ShowEvent);
                Native.Signal(ev);
                return;
            }

            try { string fresh = Path.Combine(Agent.Dir, "BHTAgent.new.exe"); if (File.Exists(fresh)) File.Delete(fresh); } catch { }

            Agent agent = new Agent();
            try { agent.LoadConfig(); }
            catch (Exception e)
            {
                MessageBox.Show(e.Message, "BHT リモート");
                return;
            }
            agent.InstallStartup();

            try
            {
                form = new AgentForm(agent);
                // 更新で立ち上がり直したときは画面を隠したまま (初期設定中は隠さない)
                form.StartHidden = Array.IndexOf(args, "/hidden") >= 0 && agent.Paired;
                agent.OnUi = delegate(object s, EventArgs e) { try { form.Invoke((EventHandler)s); } catch { } };
                agent.Start();
                Thread w = new Thread(new ThreadStart(WaitShow));
                w.IsBackground = true;
                w.Start();
                Application.Run(form);
            }
            catch (Exception e)
            {
                // 画面が出せなくても遠隔管理は続ける（PC から直せるように）
                form = null;
                agent.OnUi = null;
                Agent.Log("画面を出せません。画面なしで動きます: " + e.ToString());
                agent.Start();
                quit.WaitOne();
            }
            agent.Stop();
            Native.ExitNow();
        }

        static readonly ManualResetEvent quit = new ManualResetEvent(false);

        static void WaitShow()
        {
            IntPtr ev = Native.NamedEvent(ShowEvent);
            while (true)
            {
                if (Native.Wait(ev, 60000) && form != null)
                    try { form.Invoke(new EventHandler(form.ShowFront)); } catch { }
            }
        }

        public static void Quit()
        {
            if (form != null)
                try { form.Invoke(new EventHandler(form.CloseFromAgent)); return; } catch { }
            quit.Set();
            try { Application.Exit(); } catch { }
        }

        static void Replace(string target)
        {
            string self = Agent.ExePath;
            Exception last = null;
            for (int i = 0; i < 60; i++)       // 古い方が終わるまで最大 30 秒待つ
            {
                try
                {
                    File.Copy(self, target, true);
                    last = null;
                    break;
                }
                catch (Exception e) { last = e; Thread.Sleep(500); }
            }
            if (last != null) Agent.Log("更新に失敗: " + last.Message);
            else Agent.Log("更新しました");
            // 立ち上げ直した方は画面を隠して始める (動いている整理券アプリなどの前に出ないように)
            ProcessStartInfo si = new ProcessStartInfo(target, "/hidden");
            si.UseShellExecute = true;
            Process.Start(si);
        }
    }
}
