using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using DNWA.BHTCL;

namespace RfidReader
{
    // BHT-1281Q 用 読み取りテスト
    //  RFID モード
    //   - トリガ(グリップトリガ含む)を押している間タグを読み取る(モメンタリ)
    //   - 読んだタグを UII(EPC) ごとにまとめ、回数と最新 RSSI を表示
    //  QR モード
    //   - トリガを押している間 QR コード(マイクロ QR、SQRC 含む)を読み取る
    //   - 読んだ順に履歴を表示。SQRC は暗号キーが一致すれば非公開部も表示
    //  共通
    //   - 「連続読取」でトリガなしの連続読み取りに切り替え
    //   - 「保存」で実行ファイルと同じフォルダに CSV を書き出す
    //  RFID とスキャナは同時に開かず、モードを切り替えるたびに閉じて開き直す。
    public class MainForm : Form
    {
        private enum Mode { Rfid, Qr }

        // QR の読み取り許可コード。"Q:E" は QR(連結コードは編集してまとめる)、
        // "Q:UD" は SQRC(暗号キー一致なら非公開部も、不一致なら公開部のみ)。
        // 端末がこの組み合わせを受け付けない場合は "Q" (QR と SQRC 公開部) に落とす。
        private const string QR_RD_TYPE = "Q:E,Q:UD";
        private const string QR_RD_TYPE_FALLBACK = "Q";

        private Mode mode = Mode.Rfid;
        private bool continuous;

        private RFID rfid;
        private Scanner scanner;

        private readonly Dictionary<string, ListViewItem> rows = new Dictionary<string, ListViewItem>();
        private readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        private int totalReads;
        private int qrReads;

        private Button btnRfid;
        private Button btnQr;
        private Label lblStatus;
        private Label lblCount;
        private ListView rfidList;
        private ListView qrList;
        private TextBox txtDetail;
        private Button btnMode;
        private Button btnClear;
        private Button btnSave;
        private Button btnExit;

        public MainForm()
        {
            BuildUi();
            SwitchMode(Mode.Rfid);
        }

        // ---- 画面 ----

        private void BuildUi()
        {
            Text = "RFID/QR読取";
            BackColor = Color.White;

            btnRfid = MakeButton("RFID", 4, 4, 30);
            btnQr = MakeButton("QR", 162, 4, 30);
            btnRfid.Click += new EventHandler(OnRfidTabClick);
            btnQr.Click += new EventHandler(OnQrTabClick);

            lblStatus = new Label();
            lblStatus.Location = new Point(4, 38);
            lblStatus.Size = new Size(312, 20);

            lblCount = new Label();
            lblCount.Location = new Point(4, 58);
            lblCount.Size = new Size(312, 22);
            lblCount.Font = new Font(Font.Name, 11F, FontStyle.Bold);

            rfidList = new ListView();
            rfidList.Location = new Point(4, 82);
            rfidList.Size = new Size(312, 300);
            rfidList.View = View.Details;
            rfidList.FullRowSelect = true;
            rfidList.Columns.Add("UII (EPC)", 200, HorizontalAlignment.Left);
            rfidList.Columns.Add("回数", 44, HorizontalAlignment.Right);
            rfidList.Columns.Add("RSSI", 60, HorizontalAlignment.Right);

            qrList = new ListView();
            qrList.Location = new Point(4, 82);
            qrList.Size = new Size(312, 220);
            qrList.View = View.Details;
            qrList.FullRowSelect = true;
            qrList.Columns.Add("時刻", 66, HorizontalAlignment.Left);
            qrList.Columns.Add("種別", 50, HorizontalAlignment.Left);
            qrList.Columns.Add("データ", 190, HorizontalAlignment.Left);
            qrList.SelectedIndexChanged += new EventHandler(OnQrSelected);

            // 選んだ(または最後に読んだ)QR の中身を全文表示する
            txtDetail = new TextBox();
            txtDetail.Location = new Point(4, 306);
            txtDetail.Size = new Size(312, 76);
            txtDetail.Multiline = true;
            txtDetail.ReadOnly = true;
            txtDetail.ScrollBars = ScrollBars.Vertical;

            btnMode = MakeButton("連続読取", 4, 388, 34);
            btnClear = MakeButton("クリア", 162, 388, 34);
            btnSave = MakeButton("保存", 4, 426, 34);
            btnExit = MakeButton("終了", 162, 426, 34);

            btnMode.Click += new EventHandler(OnModeClick);
            btnClear.Click += new EventHandler(OnClearClick);
            btnSave.Click += new EventHandler(OnSaveClick);
            btnExit.Click += new EventHandler(OnExitClick);

            Controls.Add(btnRfid);
            Controls.Add(btnQr);
            Controls.Add(lblStatus);
            Controls.Add(lblCount);
            Controls.Add(rfidList);
            Controls.Add(qrList);
            Controls.Add(txtDetail);
            Controls.Add(btnMode);
            Controls.Add(btnClear);
            Controls.Add(btnSave);
            Controls.Add(btnExit);
        }

        private Button MakeButton(string text, int x, int y, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(154, h);
            return b;
        }

        private void SwitchMode(Mode m)
        {
            CloseReader();
            CloseScanner();
            mode = m;

            bool isRfid = (m == Mode.Rfid);
            rfidList.Visible = isRfid;
            qrList.Visible = !isRfid;
            txtDetail.Visible = !isRfid;
            // 選択中のモードのボタンを押せなくして、今どちらかを示す
            btnRfid.Enabled = !isRfid;
            btnQr.Enabled = isRfid;

            if (isRfid) OpenReader(false);
            else OpenScanner(false);
            UpdateCount();
        }

        private void SetRunState(bool cont, string idleText)
        {
            continuous = cont;
            lblStatus.Text = cont ? "連続読取中" : idleText;
            btnMode.Text = cont ? "停止" : "連続読取";
        }

        private void UpdateCount()
        {
            if (mode == Mode.Rfid)
                lblCount.Text = "タグ " + rows.Count + " 枚 / 読取 " + totalReads + " 回";
            else
                lblCount.Text = "QR 読取 " + qrReads + " 回";
        }

        // ---- RFID ----

        private void OpenReader(bool cont)
        {
            CloseReader();
            try
            {
                rfid = new RFID();
                rfid.OnDone += new EventHandler(OnRfidDone);

                RFID.EnableParameter p = new RFID.EnableParameter();
                p.ReaderMode = cont ? EN_READER_MODE.CONTINUOUS : EN_READER_MODE.MOMENTARY;
                p.ReaderNotify = EN_READER_NOTIFY.SOUND | EN_READER_NOTIFY.LED;
                rfid.Enable(p);

                SetRunState(cont, "トリガを押している間タグを読み取ります");
            }
            catch (Exception ex)
            {
                lblStatus.Text = "RFIDを開けません: " + ex.Message;
                CloseReader();
            }
        }

        private void CloseReader()
        {
            if (rfid == null) return;
            try { rfid.OnDone -= new EventHandler(OnRfidDone); } catch { }
            try { rfid.Disable(); } catch { }
            try { rfid.Dispose(); } catch { }
            rfid = null;
        }

        private void OnRfidDone(object sender, EventArgs e)
        {
            if (InvokeRequired)
            {
                Invoke(new EventHandler(OnRfidDone), new object[] { sender, e });
                return;
            }
            DrainTags();
        }

        // RFID バッファに溜まったタグを全部取り出す(最大 500 枚で読み取りが止まるため)
        private void DrainTags()
        {
            if (rfid == null) return;
            rfidList.BeginUpdate();
            try
            {
                while (rfid.GetTagNum() > 0)
                {
                    RFID.DataLengthEx len = rfid.GetDataLengthEx();
                    RFID.GetDataParameter gp = new RFID.GetDataParameter();
                    int n = rfid.GetData(gp);
                    if (n <= 0) break;

                    byte[] buf = gp.Buffer;
                    int pc = len.PC;
                    int uii = len.UII;
                    if (pc < 0 || uii <= 0 || pc + uii > n)
                    {
                        // 長さ情報が取れないときは先頭 2 byte(PC)を飛ばした残りを UII とみなす
                        pc = 2;
                        uii = n - 2;
                    }
                    if (uii <= 0) continue;

                    AddTag(ToHex(buf, pc, uii), gp.RSSI);
                }
            }
            catch (Exception ex)
            {
                lblStatus.Text = "読取エラー: " + ex.Message;
            }
            finally
            {
                rfidList.EndUpdate();
            }
            UpdateCount();
        }

        private void AddTag(string uii, short rssi)
        {
            totalReads++;
            string rssiText = (rssi / 10.0).ToString("0.0");

            ListViewItem item;
            if (rows.TryGetValue(uii, out item))
            {
                counts[uii] = counts[uii] + 1;
                item.SubItems[1].Text = counts[uii].ToString();
                item.SubItems[2].Text = rssiText;
            }
            else
            {
                item = new ListViewItem(uii);
                item.SubItems.Add("1");
                item.SubItems.Add(rssiText);
                rfidList.Items.Add(item);
                rows[uii] = item;
                counts[uii] = 1;
            }
        }

        private static string ToHex(byte[] b, int offset, int length)
        {
            StringBuilder sb = new StringBuilder(length * 2);
            for (int i = offset; i < offset + length && i < b.Length; i++)
                sb.Append(b[i].ToString("X2"));
            return sb.ToString();
        }

        // ---- QR (スキャナ) ----

        private void OpenScanner(bool cont)
        {
            CloseScanner();
            string err = TryOpenScanner(cont, QR_RD_TYPE);
            if (err != null)
                err = TryOpenScanner(cont, QR_RD_TYPE_FALLBACK);

            if (err == null)
                SetRunState(cont, "トリガを押している間QRを読み取ります");
            else
                lblStatus.Text = "スキャナを開けません: " + err;
        }

        private string TryOpenScanner(bool cont, string rdType)
        {
            try
            {
                scanner = new Scanner();
                scanner.OnDone += new EventHandler(OnScanDone);
                scanner.RdMode = cont ? "C" : "M";
                scanner.RdType = rdType;
                scanner.PortOpen = true;
                return null;
            }
            catch (Exception ex)
            {
                CloseScanner();
                return ex.Message;
            }
        }

        private void CloseScanner()
        {
            if (scanner == null) return;
            try { scanner.OnDone -= new EventHandler(OnScanDone); } catch { }
            try { if (scanner.PortOpen) scanner.PortOpen = false; } catch { }
            try { scanner.Dispose(); } catch { }
            scanner = null;
        }

        private void OnScanDone(object sender, EventArgs e)
        {
            if (InvokeRequired)
            {
                Invoke(new EventHandler(OnScanDone), new object[] { sender, e });
                return;
            }
            ReadCode();
        }

        // バーコードバッファから読み出す。読み出さないと次のコードを読めない。
        private void ReadCode()
        {
            if (scanner == null) return;
            try
            {
                char type = scanner.InBufferType;
                byte[] buf = new byte[Scanner.MAX_2DCODE_LEN];
                int n = scanner.Input(buf, 0, Scanner.ALL_BUFFER);
                if (n <= 0) return;

                // SQRC は非公開部の桁数が取れる。非公開部はデータの末尾にあるものとして分ける
                // (実機で要確認)。
                int secret = 0;
                try { secret = scanner.LastSQRCSecretCount; } catch { }
                if (secret < 0 || secret > n) secret = 0;

                string pub = Decode(buf, 0, n - secret);
                string sec = secret > 0 ? Decode(buf, n - secret, secret) : null;
                AddCode(type, pub, sec);
            }
            catch (Exception ex)
            {
                lblStatus.Text = "読取エラー: " + ex.Message;
            }
            UpdateCount();
        }

        private void AddCode(char type, string pub, string sec)
        {
            qrReads++;
            string kind = sec != null ? "SQRC" : TypeName(type);
            string oneLine = pub.Replace("\r", " ").Replace("\n", " ");

            ListViewItem item = new ListViewItem(DateTime.Now.ToString("HH:mm:ss"));
            item.SubItems.Add(kind);
            item.SubItems.Add(oneLine);
            item.Tag = new string[] { pub, sec };
            qrList.Items.Insert(0, item);

            ShowDetail(kind, pub, sec);
        }

        private void OnQrSelected(object sender, EventArgs e)
        {
            if (qrList.SelectedIndices.Count == 0) return;
            ListViewItem item = qrList.Items[qrList.SelectedIndices[0]];
            string[] d = (string[])item.Tag;
            ShowDetail(item.SubItems[1].Text, d[0], d[1]);
        }

        private void ShowDetail(string kind, string pub, string sec)
        {
            string text = "[" + kind + "] " + pub;
            if (sec != null) text += "\r\n[非公開部] " + sec;
            txtDetail.Text = text;
        }

        private static string TypeName(char t)
        {
            switch (t)
            {
                case 'Q': return "QR";
                case 'G': return "iQR";
                case 'Z': return "DataMatrix";
                case 'Y': return "PDF417";
                default: return t == '\0' ? "?" : t.ToString();
            }
        }

        // QR の中身は UTF-8 のことも Shift_JIS のこともあるので、UTF-8 として正しければ UTF-8、
        // そうでなければ Shift_JIS(コードページ 932)として読む。
        private static string Decode(byte[] b, int offset, int len)
        {
            if (len <= 0) return "";
            if (IsUtf8(b, offset, len))
                return Encoding.UTF8.GetString(b, offset, len);
            try
            {
                return Encoding.GetEncoding(932).GetString(b, offset, len);
            }
            catch
            {
                return Encoding.UTF8.GetString(b, offset, len);
            }
        }

        private static bool IsUtf8(byte[] b, int offset, int len)
        {
            int i = offset, end = offset + len;
            while (i < end)
            {
                byte c = b[i];
                int follow;
                if (c < 0x80) follow = 0;
                else if (c >= 0xC2 && c <= 0xDF) follow = 1;
                else if (c >= 0xE0 && c <= 0xEF) follow = 2;
                else if (c >= 0xF0 && c <= 0xF4) follow = 3;
                else return false;
                if (i + follow >= end && follow > 0) return false;
                for (int k = 1; k <= follow; k++)
                    if ((b[i + k] & 0xC0) != 0x80) return false;
                i += follow + 1;
            }
            return true;
        }

        // ---- ボタン ----

        private void OnRfidTabClick(object sender, EventArgs e)
        {
            SwitchMode(Mode.Rfid);
        }

        private void OnQrTabClick(object sender, EventArgs e)
        {
            SwitchMode(Mode.Qr);
        }

        private void OnModeClick(object sender, EventArgs e)
        {
            if (mode == Mode.Rfid) OpenReader(!continuous);
            else OpenScanner(!continuous);
        }

        private void OnClearClick(object sender, EventArgs e)
        {
            if (mode == Mode.Rfid)
            {
                rows.Clear();
                counts.Clear();
                totalReads = 0;
                rfidList.Items.Clear();
                if (rfid != null)
                {
                    try { rfid.ClearRereadData(); } catch { }
                }
            }
            else
            {
                qrReads = 0;
                qrList.Items.Clear();
                txtDetail.Text = "";
            }
            UpdateCount();
        }

        private void OnSaveClick(object sender, EventArgs e)
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().GetName().CodeBase);
                string prefix = mode == Mode.Rfid ? "rfid_" : "qr_";
                string path = Path.Combine(dir, prefix + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
                using (StreamWriter w = new StreamWriter(path, false, Encoding.UTF8))
                {
                    if (mode == Mode.Rfid)
                    {
                        w.WriteLine("uii,count,rssi_dbm");
                        foreach (ListViewItem item in rfidList.Items)
                            w.WriteLine(item.Text + "," + item.SubItems[1].Text + "," + item.SubItems[2].Text);
                    }
                    else
                    {
                        w.WriteLine("time,type,data,secret");
                        // 画面は新しい順なので、古い順に書き出す
                        for (int i = qrList.Items.Count - 1; i >= 0; i--)
                        {
                            ListViewItem item = qrList.Items[i];
                            string[] d = (string[])item.Tag;
                            w.WriteLine(item.Text + "," + item.SubItems[1].Text + "," + Csv(d[0]) + "," + Csv(d[1]));
                        }
                    }
                }
                lblStatus.Text = "保存: " + path;
            }
            catch (Exception ex)
            {
                lblStatus.Text = "保存失敗: " + ex.Message;
            }
        }

        private static string Csv(string s)
        {
            if (s == null) return "";
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        private void OnExitClick(object sender, EventArgs e)
        {
            Close();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            CloseReader();
            CloseScanner();
            base.OnClosing(e);
        }
    }
}
