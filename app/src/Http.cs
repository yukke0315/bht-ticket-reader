// HTTP の要求を別スレッドで送り、終わったら UI スレッドに結果を返す。
// HttpWebRequest の Timeout が効かない場面 (名前解決など) に備えて、画面側でも時間切れを見張る。
// 相手は会場の PC の中継 (relay/relay.py)。X-Reader-Key ヘッダーで ticket.ini の reader_key を送る。
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TicketReader
{
    public class HttpReply
    {
        public int Seq;
        public string Body;       // 成功したときの本文
        public string Error;      // 失敗したときの日本語の説明 (null なら成功)
    }

    public delegate void HttpDone(HttpReply reply);

    public static class Http
    {
        public static void Send(Control owner, int seq, string method, string url, string body, string readerKey,
                                int timeoutMs, HttpDone done)
        {
            Thread t = new Thread(delegate()
            {
                HttpReply r = new HttpReply();
                r.Seq = seq;
                try { r.Body = Request(method, url, body, readerKey, timeoutMs); }
                catch (WebException ex) { r.Error = Describe(ex); }
                catch (Exception ex) { r.Error = "通信エラー: " + ex.Message; }
                try { owner.BeginInvoke(done, new object[] { r }); }
                catch (Exception) { }   // 窓が閉じた後
            });
            t.IsBackground = true;
            t.Start();
        }

        private static string Request(string method, string url, string body, string readerKey, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.KeepAlive = false;
            req.AllowAutoRedirect = false;
            if (readerKey.Length > 0) req.Headers["X-Reader-Key"] = readerKey;
            if (body != null)
            {
                byte[] data = Encoding.ASCII.GetBytes(body);
                req.ContentType = "application/x-www-form-urlencoded";
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            }
            using (HttpWebResponse res = (HttpWebResponse)req.GetResponse())
            {
                if (res.StatusCode != HttpStatusCode.OK)
                    throw new WebException("HTTP " + (int)res.StatusCode, WebExceptionStatus.ProtocolError);
                return ReadBody(res);
            }
        }

        private static string ReadBody(HttpWebResponse res)
        {
            using (StreamReader r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                return r.ReadToEnd();
        }

        private static string Describe(WebException ex)
        {
            switch (ex.Status)
            {
                case WebExceptionStatus.Timeout: return "応答がありません (時間切れ)";
                case WebExceptionStatus.NameResolutionFailure: return "中継が見つかりません";
                case WebExceptionStatus.ConnectFailure: return "中継 (PC) につながりません";
                case WebExceptionStatus.ConnectionClosed:
                case WebExceptionStatus.ReceiveFailure: return "応答が途中で切れました";
                case WebExceptionStatus.SendFailure: return "送信に失敗しました";
                case WebExceptionStatus.ProtocolError:
                    HttpWebResponse res = ex.Response as HttpWebResponse;
                    if (res == null) return "サーバーエラー";
                    // 中継は本番に届かないとき 502 と message= を返す
                    string msg = "";
                    try { msg = ApiResult.Parse(ReadBody(res)).Message; }
                    catch (Exception) { }
                    return msg.Length > 0 ? msg : "サーバーエラー (HTTP " + (int)res.StatusCode + ")";
            }
            return "通信エラー (" + ex.Status + ")";
        }
    }
}
