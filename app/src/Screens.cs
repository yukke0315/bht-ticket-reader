// 整理券リーダーの画面の描き方 (MainForm の続き)。デザイン: 画面デザインのキャンバス (Artifact) のとおり。
//   - 上: 紺の帯に「ブース A」と時刻だけ。
//   - 下: 画面のすぐ下にある 3 つのキー (左 BKSP・中 SCAN・右 ENT) を ▼ で指し、押すと何が起きるかを短く書く。
//         左は「戻る・やめる」(灰)、右は主な操作 (緑 = 開始、紺 = 呼ぶ、黄 = 注意して通す)。
//   - 文字は大きく、1 画面に言うことは 1〜2 行まで。結果は画面ごと緑か赤に塗る。
// 大きさは 320x480 を基準にした px で決め、画面の高さに合わせて伸び縮みさせる (U())。
using System;
using System.Drawing;
using System.Windows.Forms;

namespace TicketReader
{
    // 結果画面の下のキー
    public enum ResKeys { None, Next, Back, Again, Retry }

    public partial class MainForm
    {
        private enum KeyLook { None, Sub, Soft, Go, Ok, Warn }

        private static readonly Color DotMid = Color.FromArgb(0x8F, 0x96, 0xA7);
        private static readonly Color DotLight = Color.FromArgb(0xC7, 0xCB, 0xD3);

        private Bitmap buffer;
        private Font fHuge, fBig, fLead, fMid, fKey, fSmall, fTiny;
        private int hHuge, hBig, hLead, hMid, hKey, hSmall, hTiny;   // 行の高さ (CF の Font には Height が無い)

        // 320x480 の画面での px を、今の画面の大きさに直す
        private int U(int px) { return px * Math.Max(1, ClientSize.Height) / 480; }

        private int HeaderHeight { get { return Math.Max(28, U(40)); } }
        private int KeyBarHeight { get { return U(72); } }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (buffer != null) { buffer.Dispose(); buffer = null; }
            fHuge = null;
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }   // ちらつき防止 (OnPaint で全部塗る)

        protected override void OnPaint(PaintEventArgs e)
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            if (buffer == null) buffer = new Bitmap(w, h);
            using (Graphics g = Graphics.FromImage(buffer))
            {
                if (fHuge == null) MakeFonts(g, h);
                Draw(g, w, h);
            }
            e.Graphics.DrawImage(buffer, 0, 0);
        }

        // 文字の大きさ (px、320x480 のとき) -> ポイント
        private void MakeFonts(Graphics g, int h)
        {
            string name = Font.Name;
            float k = 72f / g.DpiY * h / 480f;
            fHuge = new Font(name, 72 * k, FontStyle.Bold);
            fBig = new Font(name, 40 * k, FontStyle.Bold);
            fLead = new Font(name, 28 * k, FontStyle.Bold);
            fMid = new Font(name, 24 * k, FontStyle.Bold);
            fKey = new Font(name, 22 * k, FontStyle.Bold);
            fSmall = new Font(name, 20 * k, FontStyle.Regular);
            fTiny = new Font(name, 16 * k, FontStyle.Bold);
            hHuge = LineH(g, fHuge); hBig = LineH(g, fBig); hLead = LineH(g, fLead); hMid = LineH(g, fMid);
            hKey = LineH(g, fKey); hSmall = LineH(g, fSmall); hTiny = LineH(g, fTiny);
        }

        private static int LineH(Graphics g, Font f) { return (int)g.MeasureString("A-0あ", f).Height; }

        private int H(Font f)
        {
            if (f == fHuge) return hHuge;
            if (f == fBig) return hBig;
            if (f == fLead) return hLead;
            if (f == fMid) return hMid;
            if (f == fKey) return hKey;
            if (f == fTiny) return hTiny;
            return hSmall;
        }

        // 指で押せるところ (最後に描いた画面のもの)。押すと、そこに書いたキーを押したのと同じにする
        private readonly System.Collections.Generic.List<Rectangle> tapRects = new System.Collections.Generic.List<Rectangle>();
        private readonly System.Collections.Generic.List<Keys> tapKeys = new System.Collections.Generic.List<Keys>();

        private void Tap(Rectangle r, Keys k) { tapRects.Add(r); tapKeys.Add(k); }

        // 一覧の行の位置 (指で選ぶ用)。listArea は行の並ぶ範囲 (ドラッグでスクロール)
        private readonly System.Collections.Generic.List<Rectangle> listRowRects = new System.Collections.Generic.List<Rectangle>();
        private readonly System.Collections.Generic.List<int> listRowIdx = new System.Collections.Generic.List<int>();
        private Rectangle listArea = Rectangle.Empty;
        private int listRowPitch = 1;
        private int listMaxTop, listAvail, listHeadH;

        // top 行目から並べたときに見える行数 (DrawList と同じ数え方)
        private int ListRowsFrom(int top)
        {
            System.Collections.Generic.List<string[]> lines = ListLines();
            int used = 0, rows = 0;
            for (int i = top; i < lines.Count; i++)
            {
                int lh = lines[i][0] == "h" ? listHeadH : listRowPitch;
                if (used + lh > listAvail) break;
                used += lh; rows++;
            }
            return Math.Max(1, rows);
        }

        private int ListRowAt(int x, int y)
        {
            for (int i = 0; i < listRowRects.Count; i++)
                if (listRowRects[i].Contains(x, y)) return listRowIdx[i];
            return -1;
        }

        private bool TapAt(int x, int y, out Keys k)
        {
            k = Keys.None;
            for (int i = 0; i < tapRects.Count; i++)
                if (tapRects[i].Contains(x, y)) { k = tapKeys[i]; return true; }
            return false;
        }

        private void Draw(Graphics g, int w, int h)
        {
            tapRects.Clear();
            tapKeys.Clear();
            listRowRects.Clear();
            listRowIdx.Clear();
            listArea = Rectangle.Empty;
            Color bg = screen == Screen.Result ? resColor : Paper;
            Fill(g, bg, 0, 0, w, h);
            DrawHeader(g, w);

            int top = HeaderHeight;
            switch (screen)
            {
                case Screen.Wait: DrawWait(g, w, h, top); break;
                case Screen.Lookup:
                case Screen.Starting:
                case Screen.CallLoading:
                case Screen.Calling:
                case Screen.ListLoading:
                case Screen.Restoring:
                case Screen.Ending: DrawBusy(g, w, h, top); break;
                case Screen.Printing: DrawBusy(g, w, h, top); break;
                case Screen.Issuing: DrawBusy(g, w, h, top); break;
                case Screen.Issue: DrawIssue(g, w, h, top); break;
                case Screen.EndConfirm: DrawEnd(g, w, h, top); break;
                case Screen.Absent: DrawAbsent(g, w, h, top); break;
                case Screen.Confirm: DrawConfirm(g, w, h, top); break;
                case Screen.Settings: DrawSettings(g, w, h, top); break;
                case Screen.CallConfirm: DrawCall(g, w, h, top); break;
                case Screen.List: DrawList(g, w, h, top); break;
                case Screen.Result: DrawResult(g, w, h, top); break;
            }
        }

        private void DrawHeader(Graphics g, int w)
        {
            int hh = HeaderHeight;
            Fill(g, Navy, 0, 0, w, hh);
            string title = screen == Screen.Settings ? "設定"
                         : screen == Screen.List ? "待ち " + list.Rows.Count + " 組"
                         : cfg.Booth.Length > 0 ? "ブース " + cfg.Booth : "ブース未設定";
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                g.DrawString(title, fMid, b, U(12), (hh - hMid) / 2);
                string now = Clock.Now.ToString("HH:mm");
                SizeF ns = g.MeasureString(now, fMid);
                int x = (int)(w - ns.Width - U(12));
                g.DrawString(now, fMid, b, x, (hh - hMid) / 2);
                if (battery >= 0) DrawBattery(g, x - U(12), hh);
            }
        }

        // ---- 電池 (ヘッダーの時刻の左) ----
        // 30 秒ごとに読む。20% 以下は赤、充電中は稲妻を重ねる
        private int battery = -1;
        private bool batteryAc;
        private int batteryTicks;

        private void PollBattery()
        {
            if (batteryTicks-- > 0) return;
            batteryTicks = 60;   // 時計 (0.5 秒) x 60
            bool ac;
            int p = Native.Battery(out ac);
            if (p != battery || ac != batteryAc)
            {
                if (battery >= 0 && p >= 0 && p <= 20 && battery > 20) Log.Write("battery low " + p + "%");
                battery = p; batteryAc = ac;
                Invalidate(new Rectangle(0, 0, ClientSize.Width, HeaderHeight));
            }
        }

        // right = 右端。「85%」と電池の絵を右から並べる
        private void DrawBattery(Graphics g, int right, int hh)
        {
            bool low = battery <= 20 && !batteryAc;
            Color c = low ? Color.FromArgb(0xFF, 0x8A, 0x80) : Color.White;   // 紺の上で読める明るい赤
            string pct = battery + "%";
            SizeF ps = g.MeasureString(pct, fTiny);
            int tx = right - (int)ps.Width;
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(pct, fTiny, b, tx, (hh - hTiny) / 2);
            int bw = U(30), bh = U(16), nub = U(3), t = Math.Max(1, U(2));
            int bx = tx - U(5) - nub - bw, by = (hh - bh) / 2;
            Fill(g, c, bx, by, bw, t);                        // 外枠
            Fill(g, c, bx, by + bh - t, bw, t);
            Fill(g, c, bx, by, t, bh);
            Fill(g, c, bx + bw - t, by, t, bh);
            Fill(g, c, bx + bw, by + bh / 4, nub, bh - bh / 2);   // 端子
            int inner = bw - t * 4;
            int fill = Math.Max(battery > 0 ? 1 : 0, inner * battery / 100);
            Fill(g, low ? Red : c, bx + t * 2, by + t * 2, fill, bh - t * 4);
            if (batteryAc)
            {
                int cx = bx + bw / 2, cy = by + bh / 2, s = bh / 2;
                Point[] bolt = {
                    new Point(cx + s / 3, cy - s - t), new Point(cx - s / 2, cy + s / 6), new Point(cx, cy + s / 6),
                    new Point(cx - s / 3, cy + s + t), new Point(cx + s / 2, cy - s / 6), new Point(cx, cy - s / 6) };
                using (SolidBrush nb = new SolidBrush(Navy)) g.FillPolygon(nb, bolt);
                using (Pen p = new Pen(Yellow)) g.DrawPolygon(p, bolt);
            }
        }

        // ---- 下のキーの帯 (画面のすぐ下の BKSP・SCAN・ENT を ▼ で指す) ----

        private void DrawKeys(Graphics g, int w, int h, string l, KeyLook lk, string c, KeyLook ck, string r, KeyLook rk)
        {
            int bh = KeyBarHeight, gap = U(6);
            int y = h - bh;
            int cw = (w - gap * 4) / 3;
            string[] labels = { l, c, r };
            KeyLook[] looks = { lk, ck, rk };
            Color soft = screen == Screen.Result ? Color.White : Dim;
            for (int i = 0; i < 3; i++)
            {
                if (looks[i] == KeyLook.None || string.IsNullOrEmpty(labels[i])) continue;
                int x = gap + i * (cw + gap);
                // 左 = BKSP、右 = ENT と同じ。中 (SCAN の「スキャン」) はトリガーで読むので押せなくする
                if (i == 0) Tap(new Rectangle(x, y, cw, bh), (Keys)cfg.KeyBack);
                else if (i == 2) Tap(new Rectangle(x, y, cw, bh), Keys.Enter);
                Color fg = Ink;
                switch (looks[i])
                {
                    case KeyLook.Sub: Fill(g, Gray, x, y, cw, bh); break;
                    case KeyLook.Go: Fill(g, Navy, x, y, cw, bh); fg = Color.White; break;
                    case KeyLook.Ok: Fill(g, Green, x, y, cw, bh); fg = Color.White; break;
                    case KeyLook.Warn: Fill(g, Yellow, x, y, cw, bh); break;
                    case KeyLook.Soft: fg = soft; break;
                }
                // ▼ (下のキーを指す)
                int tw = U(11), th = U(12);
                int tx = x + cw / 2, ty = y + bh - U(10) - th;
                using (SolidBrush b = new SolidBrush(fg))
                    g.FillPolygon(b, new Point[] { new Point(tx - tw, ty), new Point(tx + tw, ty), new Point(tx, ty + th) });
                // 文字 (入りきらなければ小さく、"\n" で 2 行)
                string[] lines = labels[i].Split('\n');
                Font f = lines.Length > 1 ? fTiny : fKey;
                if (lines.Length == 1 && g.MeasureString(lines[0], f).Width > cw - U(4)) f = fTiny;
                int lh = H(f);
                int ly = y + (ty - U(4) - y - lh * lines.Length) / 2;
                foreach (string s in lines)
                {
                    SizeF sz = g.MeasureString(s, f);
                    using (SolidBrush b = new SolidBrush(fg)) g.DrawString(s, f, b, x + (cw - sz.Width) / 2, ly);
                    ly += lh;
                }
            }
        }

        // ---- 待機 ----

        private void DrawWait(Graphics g, int w, int h, int top)
        {
            int bottom = h - KeyBarHeight;
            int y = bottom - U(8);
            if (cfg.Direct)
            {
                // 整理券を持っていない人に発行する (0 か指で押す)
                int bh = U(50), x0 = U(16);
                int by = bottom - U(12) - bh;
                DrawMenuButton(g, x0, by, w - x0 * 2, bh, "0", "整理券を発行", Navy);
                Tap(new Rectangle(x0, by, w - x0 * 2, bh), Keys.D0);
                y = by - U(8);
            }
            int size = U(cfg.Direct ? 104 : 120);
            int gy = top + (y - top - size - U(16) - hBig) / 2 - U(6);
            DrawQrIcon(g, (w - size) / 2, gy, size);
            Center(g, "QRをスキャン", fBig, Ink, gy + size + U(16), w);
            if (!cfg.Direct && cfg.ReaderKey.Length == 0) { y -= hSmall; Center(g, "中継の鍵がありません", fSmall, Red, y, w); }
            if (device.OpenError != null) { y -= hMid + U(2); Center(g, "スキャナーを開けません", fMid, Red, y, w); }
            if (lastLine.Length > 0) { y -= hSmall + U(2); Center(g, lastLine, fSmall, Dim, y, w); }
            if (cfg.Direct) DrawKeys(g, w, h, "一覧", KeyLook.Sub, "スキャン", KeyLook.Soft, "呼出", KeyLook.Go);
            else DrawKeys(g, w, h, null, KeyLook.None, "スキャン", KeyLook.Soft, null, KeyLook.None);
        }

        // 四隅のかぎと小さな四角で QR を表す
        private void DrawQrIcon(Graphics g, int x, int y, int s)
        {
            int t = s * 8 / 120, arm = s * 28 / 120;
            int[,] corners = { { 0, 0, 1, 1 }, { 1, 0, -1, 1 }, { 0, 1, 1, -1 }, { 1, 1, -1, -1 } };
            for (int i = 0; i < 4; i++)
            {
                int cx = x + corners[i, 0] * s, cy = y + corners[i, 1] * s;
                int dx = corners[i, 2], dy = corners[i, 3];
                Fill(g, Navy, dx > 0 ? cx : cx - arm, dy > 0 ? cy : cy - t, arm, t);
                Fill(g, Navy, dx > 0 ? cx : cx - t, dy > 0 ? cy : cy - arm, t, arm);
            }
            int b = s * 22 / 120, a = s * 30 / 120, c = s * 68 / 120, sm = s * 10 / 120;
            Fill(g, Navy, x + a, y + a, b, b);
            Fill(g, Navy, x + c, y + a, b, b);
            Fill(g, Navy, x + a, y + c, b, b);
            Fill(g, Navy, x + c, y + c, sm, sm);
            Fill(g, Navy, x + s * 80 / 120, y + s * 80 / 120, sm, sm);
        }

        // ---- 通信中 ----

        private void DrawBusy(Graphics g, int w, int h, int top)
        {
            int bottom = h - KeyBarHeight;
            string label = screen == Screen.Lookup ? "確認中" : screen == Screen.Starting || screen == Screen.Restoring || screen == Screen.Ending ? "記録中"
                         : screen == Screen.Calling ? "呼び出し中"
                         : screen == Screen.Issuing ? "発行中"
                         : screen == Screen.Printing ? (printStatus == "printing" ? "印刷中" : printJob.Length > 0 ? "印刷待ち" : "依頼中")
                         : "読み込み中";
            int y = top + (bottom - top) * 22 / 100;
            if (look.Number.Length > 0) Center(g, look.Number, fHuge, Ink, y, w);
            y = top + (bottom - top) * 52 / 100;
            int d = U(22), gap = U(14);
            int x = (w - d * 3 - gap * 2) / 2;
            Color[] cs = { Navy, DotMid, DotLight };
            int phase = (Environment.TickCount / 500) % 3;   // 時計 (0.5 秒) ごとに濃い点が動く
            for (int i = 0; i < 3; i++)
                using (SolidBrush b = new SolidBrush(cs[(i - phase + 3) % 3])) g.FillEllipse(b, x + i * (d + gap), y, d, d);
            Center(g, label, fBig, Ink, y + d + U(20), w);
            if (screen == Screen.Printing && printJob.Length > 0)
            {
                // 受付端末が 2 秒ごとに見に来る。戻っても頼んだ印刷は取り消されない
                string sub = printStatus == "printing" ? "受付端末で印刷しています" : "受付端末が受け取るのを待っています";
                CenterFit(g, sub, Dim, y + d + U(20) + hBig + U(8), w, fSmall, fTiny);
                DrawKeys(g, w, h, "閉じる", KeyLook.Sub, null, KeyLook.None, null, KeyLook.None);
                return;
            }
            if (screen == Screen.Printing) return;   // 頼んでいる最中はやめるキーを出さない (2 枚出ないように)
            // 記録中・呼び出し中はやめると結果が分からなくなるので、やめるキーは出さない (ESC では止められる)
            if (screen == Screen.Starting || screen == Screen.Calling || screen == Screen.Restoring || screen == Screen.Ending || screen == Screen.Issuing) return;
            DrawKeys(g, w, h, "やめる", KeyLook.Sub, null, KeyLook.None, null, KeyLook.None);
        }

        // ---- 確認 (人数を決めて開始) ----

        private void DrawConfirm(Graphics g, int w, int h, int top)
        {
            int y = top;
            bool warn = look.Result == ResultKind.Warn;
            if (warn)
            {
                string detail = WarnDetail();
                int bh = U(54) + (detail.Length > 0 ? hSmall : 0);
                Fill(g, Yellow, 0, y, w, bh);
                string head = WarnHead();
                Font hf = FitFont(g, head, w - U(56), fLead, fMid, fSmall);
                SizeF hs = g.MeasureString(head, hf);
                int icon = U(30);
                int hx = (int)(w - (icon + U(10) + hs.Width)) / 2;
                int hy = y + (U(54) - H(hf)) / 2;
                DrawWarnIcon(g, hx, y + (U(54) - icon) / 2, icon);
                using (SolidBrush b = new SolidBrush(Ink)) g.DrawString(head, hf, b, hx + icon + U(10), hy);
                if (detail.Length > 0) CenterFit(g, detail, Ink, y + U(48), w, fSmall, fTiny);
                y += bh;
            }
            bool lanes = UseLanes;
            y += lanes ? U(2) : U(10);
            Center(g, look.Number, lanes ? fBig : fHuge, Ink, y, w);   // 台を並べるときは番号を少し小さく
            y += lanes ? hBig + U(2) : hHuge;
            y += DrawChip(g, Where(look), w, y) + U(6);
            if (!lanes && look.Current.Length > 0 && look.Reason != "busy")
                CenterFit(g, look.Current + " は終了になります", Red, y, w, fSmall, fTiny);

            // 人数欄 (下の帯のすぐ上)
            int boxH = lanes ? U(80) : U(96), x = U(16), bw = w - U(32);
            int by = h - KeyBarHeight - U(10) - boxH;
            if (lanes) DrawLanes(g, x, by - U(8) - U(74), bw, U(74));
            DrawPeopleBox(g, x, by, bw, boxH);

            if (warn) DrawKeys(g, w, h, "やめる", KeyLook.Sub, null, KeyLook.None, warnAck ? "もう一度\n押すと通す" : "それでも\n通す", KeyLook.Warn);
            else DrawKeys(g, w, h, "やめる", KeyLook.Sub, null, KeyLook.None, "開始", KeyLook.Ok);
        }

        // 台を横に並べる。選んでいる台は紺、体験中の台はその番号、空きは「空き」。F1〜F3 か指で選ぶ (4 台目は指だけ)
        private void DrawLanes(Graphics g, int x, int y, int bw, int bh)
        {
            int n = Math.Min(look.Lanes, 4), gap = U(6);
            int cw = (bw - gap * (n - 1)) / n;
            for (int i = 1; i <= n; i++)
            {
                int cx = x + (i - 1) * (cw + gap);
                bool sel = i == lane;
                string code = LaneCode(i);
                Fill(g, sel ? Navy : code.Length > 0 ? Gray : Color.White, cx, y, cw, bh);
                if (!sel) { Fill(g, Gray, cx, y, cw, 1); Fill(g, Gray, cx, y + bh - 1, cw, 1); }
                Color fg = sel ? Color.White : Ink;
                int ly = y + (bh - hTiny * 2 - hMid) / 2;
                // 1 行目: キーの名前 (4 台目は指で押すだけなので空ける)
                if (i <= 3)
                {
                    SizeF ks = g.MeasureString("F" + i, fTiny);
                    using (SolidBrush b = new SolidBrush(sel ? Color.White : Dim)) g.DrawString("F" + i, fTiny, b, cx + (cw - ks.Width) / 2, ly);
                }
                // 2 行目: 台
                string head = i + "台目";
                SizeF hs = g.MeasureString(head, fMid);
                using (SolidBrush b = new SolidBrush(fg)) g.DrawString(head, fMid, b, cx + (cw - hs.Width) / 2, ly + hTiny);
                // 3 行目: 体験中の番号か「空き」
                string sub = code.Length > 0 ? code : "空き";
                Color sc = sel ? (code.Length > 0 ? Yellow : Color.White) : (code.Length > 0 ? Red : Dim);
                SizeF ss = g.MeasureString(sub, fTiny);
                using (SolidBrush b = new SolidBrush(sc)) g.DrawString(sub, fTiny, b, cx + (cw - ss.Width) / 2, ly + hTiny + hMid);
                Tap(new Rectangle(cx, y, cw, bh), i == 4 ? Keys.F5 : Keys.F1 + (i - 1));
            }
        }

        // 黄色の帯の見出し (短く)
        private string WarnHead()
        {
            switch (look.Reason)
            {
                case "early": return "まだ時間の前";
                case "late": return "時間を過ぎている";
                case "not_called": return "まだ呼んでいない";
                case "absent": return "不在にした組";
                case "busy": return lane > 0 ? lane + "台目が体験中" : look.Lanes > 1 ? "全 " + look.Lanes + " 台が体験中" : "前の組が体験中";
            }
            return Messages.Reason(look.Reason);
        }

        // 見出しの下の一言 (知っておかないと困るときだけ)
        private string WarnDetail()
        {
            switch (look.Reason)
            {
                case "early":
                case "late": return look.Slot + " の枠 (いま " + Clock.Now.ToString("HH:mm") + ")";
                case "busy": return look.Current.Length > 0 ? look.Current + " を終了して開始" : "";
            }
            return "";
        }

        private static string Where(ApiResult a)
        {
            return a.Kind == "slot" && a.Slot.Length > 0 ? a.Slot + " の枠" : "順番待ち";
        }

        // 水色の丸い札 (時間枠など)。高さを返す
        private int DrawChip(Graphics g, string s, int w, int y)
        {
            SizeF sz = g.MeasureString(s, fMid);
            int ch = hMid + U(8), cw = (int)sz.Width + U(36);
            Fill(g, Pick, (w - cw) / 2, y, cw, ch);
            using (SolidBrush b = new SolidBrush(Navy)) g.DrawString(s, fMid, b, (w - sz.Width) / 2, y + U(4));
            return ch;
        }

        private void DrawWarnIcon(Graphics g, int x, int y, int s)
        {
            using (SolidBrush b = new SolidBrush(Ink))
                g.FillPolygon(b, new Point[] { new Point(x + s / 2, y), new Point(x + s, y + s), new Point(x, y + s) });
            int t = Math.Max(2, s / 10);
            Fill(g, Yellow, x + (s - t) / 2, y + s * 35 / 100, t, s * 30 / 100);
            Fill(g, Yellow, x + (s - t) / 2, y + s * 72 / 100, t, t);
        }

        // ---- 結果 (緑 / 赤) ----

        private void DrawResult(Graphics g, int w, int h, int top)
        {
            bool ok = resColor == Green;
            bool system = resBig == "!";                 // 通信エラーなど (券の問題ではない)
            string head, sub1, sub2 = resLine2;
            if (ok) { head = resTitle; sub1 = resBig + (resLine1.Length > 0 ? "　" + resLine1 : ""); }
            else if (system) { head = resTitle; sub1 = resLine1; }
            else { head = resLine1.Length > 0 ? resLine1 : resTitle; sub1 = resBig == "×" ? "" : resBig; }

            int y = top + U(36);
            int s = U(110);
            DrawResultIcon(g, (w - s) / 2, y, s, ok ? 0 : system ? 2 : 1);
            y += s + U(14);
            y += CenterFit(g, head, Color.White, y, w, fBig, fLead, fMid) + U(6);
            if (sub1.Length > 0) y += CenterFit(g, sub1, Color.White, y, w, system ? fSmall : fLead, fSmall) + U(4);
            if (sub2.Length > 0) CenterFit(g, sub2, Color.White, y, w, fSmall, fTiny);

            switch (resKeys)
            {
                case ResKeys.Next: DrawKeys(g, w, h, "戻る", KeyLook.Sub, "スキャン", KeyLook.Soft, null, KeyLook.None); break;
                case ResKeys.Back: DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, null, KeyLook.None); break;
                case ResKeys.Again: DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, "もう一度", KeyLook.Go); break;
                case ResKeys.Retry: DrawKeys(g, w, h, "やめる", KeyLook.Sub, null, KeyLook.None, "再送", KeyLook.Go); break;
            }
        }

        // 白い丸に ✓ (0) / × (1) / ! (2)
        private void DrawResultIcon(Graphics g, int x, int y, int s, int kind)
        {
            using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, x, y, s, s);
            int t = Math.Max(3, s * 11 / 110);
            using (Pen p = new Pen(resColor, t))
            {
                if (kind == 0)
                {
                    g.DrawLine(p, x + s * 29 / 110, y + s * 57 / 110, x + s * 48 / 110, y + s * 76 / 110);
                    g.DrawLine(p, x + s * 48 / 110, y + s * 76 / 110, x + s * 83 / 110, y + s * 37 / 110);
                }
                else if (kind == 1)
                {
                    g.DrawLine(p, x + s * 35 / 110, y + s * 35 / 110, x + s * 75 / 110, y + s * 75 / 110);
                    g.DrawLine(p, x + s * 75 / 110, y + s * 35 / 110, x + s * 35 / 110, y + s * 75 / 110);
                }
            }
            if (kind == 2)
            {
                Fill(g, resColor, x + (s - t) / 2, y + s * 25 / 110, t, s * 40 / 110);
                Fill(g, resColor, x + (s - t) / 2, y + s * 74 / 110, t, t);
            }
        }

        // ---- 呼び出し ----

        private void DrawCall(Graphics g, int w, int h, int top)
        {
            int y = top + U(14);
            if (look.Result != ResultKind.Ok)
            {
                CenterFit(g, Messages.Reason(look.Reason), Ink, top + (h - KeyBarHeight - top) * 40 / 100, w, fBig, fLead, fMid);
                DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, null, KeyLook.None);
                return;
            }
            Center(g, callTargetId.Length > 0 ? "選んだ組" : "次の組", fMid, Dim, y, w);
            y += hMid;
            Center(g, look.Number, fHuge, Ink, y, w);
            y += hHuge;
            y += DrawChip(g, Where(look) + (look.People > 0 ? "　" + look.People + "名" : ""), w, y) + U(6);
            bool called = look.Status == "called";
            if (called) Center(g, "呼び出し済み", fMid, Red, y, w);
            else if (look.Status == "absent") Center(g, "不在の組", fMid, Red, y, w);

            // 待ち・体験中の札 (下の帯のすぐ上)
            int th = U(72), gap = U(8), x0 = U(16);
            int tw = (w - x0 * 2 - gap) / 2;
            int ty = h - KeyBarHeight - U(12) - th;

            // 整理券を印刷 (0 か指で押す)。受付端末 (T2s) に頼む
            if (CanPrint)
            {
                int bh = U(46);
                int by = ty - U(10) - bh;
                DrawMenuButton(g, x0, by, w - x0 * 2, bh, "0", "整理券を印刷", Navy);
                Tap(new Rectangle(x0, by, w - x0 * 2, bh), Keys.D0);
            }
            DrawTile(g, x0, ty, tw, th, "待ち", look.Waiting >= 0 ? look.Waiting + " 組" : "-");
            DrawTile(g, x0 + tw + gap, ty, tw, th, "体験中", RunningShort(look));

            DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, called ? "もう一度" : "呼ぶ", KeyLook.Go);
        }

        // ---- 整理券を発行する (待機画面で 0) ----
        private void DrawIssue(Graphics g, int w, int h, int top)
        {
            int y = top + U(16);
            Center(g, "整理券を発行", fMid, Dim, y, w);
            y += hMid + U(10);
            Center(g, "順番待ち", fBig, Ink, y, w);
            y += hBig + U(8);
            DrawChip(g, "ブース " + cfg.Booth, w, y);

            int boxH = U(96), x = U(16), bw = w - U(32);
            int by = h - KeyBarHeight - U(10) - boxH;
            CenterFit(g, "受付端末で印刷します", Dim, by - U(12) - hSmall, w, fSmall, fTiny);
            DrawPeopleBox(g, x, by, bw, boxH);
            DrawKeys(g, w, h, "やめる", KeyLook.Sub, null, KeyLook.None, "発行", KeyLook.Go);
        }

        // ---- 体験を終える (待ち一覧で体験中の組を選んだ) ----
        private void DrawEnd(Graphics g, int w, int h, int top)
        {
            int y = top + U(14);
            int tagW = (int)g.MeasureString("体験中", fMid).Width + U(16);
            int mins = MinutesSince(endStarted);
            string at = endStarted.Length > 0 ? endStarted + " から" + (mins >= 0 ? " (" + mins + "分)" : "") : "";
            int atW = at.Length > 0 ? (int)g.MeasureString(at, fSmall).Width + U(8) : 0;
            int x = (w - tagW - atW) / 2;
            Fill(g, Green, x, y, tagW, hMid + U(4));
            using (SolidBrush b = new SolidBrush(Color.White)) g.DrawString("体験中", fMid, b, x + U(8), y + U(2));
            if (at.Length > 0) using (SolidBrush b = new SolidBrush(Dim)) g.DrawString(at, fSmall, b, x + tagW + U(8), y + U(2) + (hMid - hSmall) / 2);
            y += hMid + U(12);
            Center(g, look.Number, fHuge, Ink, y, w);
            y += hHuge;
            string chip = (look.Lanes > 1 && endLane > 0 ? endLane + "台目　" : "") + (look.People > 0 ? look.People + "名" : "");
            if (chip.Length > 0) y += DrawChip(g, chip, w, y);
            Center(g, "体験を終えますか？", fLead, Ink, h - KeyBarHeight - U(16) - hLead, w);
            DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, "終了", KeyLook.Go);
        }

        // ---- 不在の組 (待ち一覧で選んだ) ----
        // 番号と、戻し方を 3 つのボタンで。数字キー 1・2・3 か、ボタンを指で押す
        private void DrawAbsent(Graphics g, int w, int h, int top)
        {
            int y = top + U(10);
            int tagW = (int)g.MeasureString("不在", fMid).Width + U(16);
            string at = absentAt.Length > 0 ? absentAt + " から" : "";
            int atW = at.Length > 0 ? (int)g.MeasureString(at, fSmall).Width + U(8) : 0;
            int x = (w - tagW - atW) / 2;
            Fill(g, Red, x, y, tagW, hMid + U(4));
            using (SolidBrush b = new SolidBrush(Color.White)) g.DrawString("不在", fMid, b, x + U(8), y + U(2));
            if (at.Length > 0) using (SolidBrush b = new SolidBrush(Dim)) g.DrawString(at, fSmall, b, x + tagW + U(8), y + U(2) + (hMid - hSmall) / 2);
            y += hMid + U(8);
            Center(g, look.Number, fHuge, Ink, y, w);
            y += hHuge;
            DrawChip(g, Where(look) + (look.People > 0 ? "　" + look.People + "名" : ""), w, y);

            int x0 = U(14), bh = U(50), gap = U(6);
            int by = h - KeyBarHeight - U(10) - bh * 3 - gap * 2;
            // 券を読んで来たときは本人が目の前にいるので、1 は「いま開始する」(緑)。一覧から来たときは「すぐ呼ぶ」
            string[] labels = { absentFromScan ? "いま開始する" : "すぐ呼ぶ", "待ちの先頭へ", "待ちの最後へ" };
            for (int i = 0; i < 3; i++)
            {
                int yy = by + i * (bh + gap);
                DrawMenuButton(g, x0, yy, w - x0 * 2, bh, (i + 1).ToString(), labels[i], i == 0 && absentFromScan ? Green : Navy);
                Tap(new Rectangle(x0, yy, w - x0 * 2, bh), Keys.D1 + i);
            }
            DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, null, KeyLook.None);
        }

        private void DrawTile(Graphics g, int x, int y, int tw, int th, string label, string value)
        {
            Fill(g, Color.White, x, y, tw, th);
            int ly = y + (th - hSmall - hLead) / 2;
            using (SolidBrush dim = new SolidBrush(Dim))
            {
                SizeF ls = g.MeasureString(label, fSmall);
                g.DrawString(label, fSmall, dim, x + (tw - ls.Width) / 2, ly);
            }
            Font vf = FitFont(g, value, tw - U(8), fLead, fMid, fSmall);
            SizeF vs = g.MeasureString(value, vf);
            using (SolidBrush ink = new SolidBrush(Ink)) g.DrawString(value, vf, ink, x + (tw - vs.Width) / 2, ly + hSmall + (hLead - H(vf)) / 2);
        }

        // 体験中: 台が 2 つ以上なら「2 / 3 台」、1 台なら番号 (いなければ「なし」)
        private static string RunningShort(ApiResult a)
        {
            int n = a.Running.Length == 0 ? 0 : a.Running.Split(',').Length;
            if (a.Lanes > 1) return n + " / " + a.Lanes + " 台";
            return n == 0 ? "なし" : a.Running.Replace(",", ", ");
        }

        // ---- 待ち一覧 ----

        private void DrawList(Graphics g, int w, int h, int top)
        {
            int x0 = U(8), y = top + U(8);
            int rw = w - x0 * 2;

            System.Collections.Generic.List<string[]> lines = ListLines();
            int rowH = U(50), gap = U(6);
            int bottom = h - KeyBarHeight - hTiny - U(8);
            int avail = bottom - y + gap;
            // 見出しは低いので、行の数は高さを足して決める。最後のページは下まで埋まるように listTop を戻す
            int fromEnd = 0, used = 0;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                int lh = lines[i][0] == "h" ? hSmall + U(8) : rowH + gap;
                if (used + lh > avail) break;
                used += lh; fromEnd++;
            }
            if (listTop > lines.Count - fromEnd) listTop = Math.Max(0, lines.Count - fromEnd);
            int rows = 0;
            used = 0;
            for (int i = listTop; i < lines.Count; i++)
            {
                int lh = lines[i][0] == "h" ? hSmall + U(8) : rowH + gap;
                if (used + lh > avail) break;
                used += lh; rows++;
            }
            rows = Math.Max(1, rows);
            listRowsVisible = rows;
            listArea = new Rectangle(0, top, w, bottom - top);
            listMaxTop = Math.Max(0, lines.Count - fromEnd);
            listAvail = avail; listHeadH = hSmall + U(8);
            listRowPitch = rowH + gap;
            for (int i = listTop; i < lines.Count && i < listTop + rows; i++)
            {
                string[] l = lines[i];
                if (l[0] == "h")
                {
                    // 見出しは低く (行の半分強)
                    int hh2 = hSmall + U(8);
                    using (SolidBrush dim = new SolidBrush(Dim)) g.DrawString(l[1], fSmall, dim, x0 + U(8), y + (hh2 - hSmall) / 2);
                    y += hh2;
                    continue;
                }
                bool sel = i == listSel;
                listRowRects.Add(new Rectangle(x0, y - gap / 2, rw, rowH + gap));
                listRowIdx.Add(i);
                if (l[0] == "r")
                {
                    // 体験中: 番号、「2台目 10:21〜」、緑の札
                    string[] q = l[3].Split('|');
                    Fill(g, sel ? Navy : Color.White, x0, y, rw, rowH);
                    using (SolidBrush b = new SolidBrush(sel ? Color.White : Ink)) g.DrawString(q.Length > 1 ? q[1] : "?", fLead, b, x0 + U(12), y + (rowH - hLead) / 2);
                    string info = (list.Lanes > 1 && q.Length > 0 ? q[0] + "台目　" : "") + (q.Length > 3 && q[3].Length > 0 ? q[3] + "〜" : "");
                    using (SolidBrush b = new SolidBrush(sel ? Color.White : Dim)) g.DrawString(info, fSmall, b, x0 + U(120), y + (rowH - hSmall) / 2);
                    y += rowH + gap;
                    continue;
                }
                bool absent = l[0] == "a";
                string[] r = l[3].Split('|');
                Fill(g, sel ? Navy : Color.White, x0, y, rw, rowH);
                Color fg = sel ? Color.White : absent ? Dim : Ink;
                Color sub = sel ? Color.White : Dim;
                using (SolidBrush b = new SolidBrush(fg)) g.DrawString(r.Length > 0 ? r[0] : "?", fLead, b, x0 + U(12), y + (rowH - hLead) / 2);
                string when = (r.Length > 2 && r[1] == "slot" && r[2].Length > 0 ? r[2] : "待ち")
                            + (r.Length > 3 && r[3] != "-1" ? "　" + r[3] + "名" : "");
                using (SolidBrush b = new SolidBrush(sub)) g.DrawString(when, fSmall, b, x0 + U(120), y + (rowH - hSmall) / 2);
                if (l[2] == "called") DrawTagRight(g, "呼出済", Red, x0 + rw - U(8), y + (rowH - hTiny - U(2)) / 2);
                else if (absent) DrawTagRight(g, "不在", Dim, x0 + rw - U(8), y + (rowH - hTiny - U(2)) / 2);
                y += rowH + gap;
            }
            string foot = "タッチ・▲▼ で選ぶ";
            if (lines.Count > rows) foot += "  (" + (listTop + 1) + "-" + Math.Min(lines.Count, listTop + rows) + " / " + lines.Count + ")";
            Center(g, foot, fTiny, Dim, h - KeyBarHeight - hTiny - U(4), w);
            // 右のキーは選んだ行で変わる: 待ち = 呼ぶ、不在 = 戻す、体験中 = 終了
            string kind = listSel >= 0 && listSel < lines.Count ? lines[listSel][0] : "w";
            DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, kind == "a" ? "戻す" : kind == "r" ? "終了" : "呼ぶ", KeyLook.Go);
        }

        // 色の札 (白い文字)。幅を返す
        private int DrawTag(Graphics g, string s, Color c, int x, int y)
        {
            SizeF sz = g.MeasureString(s, fTiny);
            int tw = (int)sz.Width + U(12);
            Fill(g, c, x, y, tw, hTiny + U(2));
            using (SolidBrush b = new SolidBrush(Color.White)) g.DrawString(s, fTiny, b, x + U(6), y + U(1));
            return tw;
        }

        private void DrawTagRight(Graphics g, string s, Color c, int right, int y)
        {
            int tw = (int)g.MeasureString(s, fTiny).Width + U(12);
            DrawTag(g, s, c, right - tw, y);
        }

        // ---- 設定 (F4 を 5 回) ----

        private void DrawSettings(Graphics g, int w, int h, int top)
        {
            int y = top + U(10), x0 = U(14);
            string[,] rows = {
                { "ブース", cfg.Booth.Length > 0 ? cfg.Booth : "(見ない)" },
                { "つなぎ方", cfg.Direct ? "直接" : "中継" },
                { "宛先", cfg.Target.Replace("http://", "").Replace("https://", "") },
                { "この端末", DeviceIp() },
                { "読み取り音", cfg.ReadBeepHz > 0 ? cfg.ReadBeepHz + " Hz" : "鳴らさない" },
                { "アプリ", ExeDate() },
            };
            using (SolidBrush dim = new SolidBrush(Dim))
            using (SolidBrush ink = new SolidBrush(Ink))
            {
                for (int i = 0; i < rows.GetLength(0); i++)
                {
                    g.DrawString(rows[i, 0], fSmall, dim, x0, y);
                    Font vf = FitFont(g, rows[i, 1], w - x0 * 2 - U(100), fSmall, fTiny);
                    SizeF vs = g.MeasureString(rows[i, 1], vf);
                    g.DrawString(rows[i, 1], vf, ink, w - x0 - vs.Width, y + (hSmall - H(vf)) / 2);
                    y += hSmall + U(4);
                    Fill(g, Gray, x0, y, w - x0 * 2, 1);
                    y += U(4);
                }
            }
            int bh = U(54), gap = U(8);
            int by = h - KeyBarHeight - U(12) - bh * 2 - gap;
            if (settingsMsg.Length > 0) CenterFit(g, settingsMsg, exitArmed ? Red : Green, by - hMid - U(6), w, fMid, fSmall);
            DrawMenuButton(g, x0, by, w - x0 * 2, bh, "1", "ブースを変える", Navy);
            Tap(new Rectangle(x0, by, w - x0 * 2, bh), Keys.D1);
            Tap(new Rectangle(x0, by + bh + gap, w - x0 * 2, bh), Keys.D9);
            DrawMenuButton(g, x0, by + bh + gap, w - x0 * 2, bh, "9", exitArmed ? "もう一度 9 で終了" : "アプリを終了", Red);
            DrawKeys(g, w, h, "戻る", KeyLook.Sub, null, KeyLook.None, null, KeyLook.None);
        }

        // 人数欄 (確認・発行の画面)
        private void DrawPeopleBox(Graphics g, int x, int by, int bw, int boxH)
        {
            Fill(g, Navy, x, by, bw, boxH);
            Fill(g, Color.White, x + U(3), by + U(3), bw - U(6), boxH - U(6));
            using (SolidBrush ink = new SolidBrush(Ink))
            using (SolidBrush dim = new SolidBrush(Dim))
            {
                int ly = by + (boxH - hMid - hTiny) / 2;
                g.DrawString("人数", fMid, ink, x + U(16), ly);
                g.DrawString("数字キーで変更", fTiny, dim, x + U(16), ly + hMid);
                string n = people.ToString();
                SizeF us = g.MeasureString(" 名", fLead);
                SizeF ns = g.MeasureString(n, fHuge);
                int right = x + bw - U(16);
                g.DrawString(" 名", fLead, ink, right - us.Width, by + boxH / 2 + hHuge * 2 / 10 - hLead / 2);
                g.DrawString(n, fHuge, ink, right - us.Width - ns.Width, by + (boxH - hHuge) / 2);
            }
        }

        private void DrawMenuButton(Graphics g, int x, int y, int bw, int bh, string num, string label, Color c)
        {
            int t = U(2);
            Fill(g, c, x, y, bw, bh);
            Fill(g, Color.White, x + t, y + t, bw - t * 2, bh - t * 2);
            int s = U(34);
            int sy = y + (bh - s) / 2;
            Fill(g, c, x + U(12), sy, s, s);
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                SizeF ns = g.MeasureString(num, fMid);
                g.DrawString(num, fMid, b, x + U(12) + (s - ns.Width) / 2, sy + (s - hMid) / 2);
            }
            using (SolidBrush b = new SolidBrush(Ink)) g.DrawString(label, fMid, b, x + U(12) + s + U(12), y + (bh - hMid) / 2);
        }

        // ---- 文字の道具 ----

        private static void Fill(Graphics g, Color c, int x, int y, int w, int h)
        {
            using (SolidBrush b = new SolidBrush(c)) g.FillRectangle(b, new Rectangle(x, y, w, h));
        }

        private static void Center(Graphics g, string s, Font f, Color c, int y, int w)
        {
            if (string.IsNullOrEmpty(s)) return;
            SizeF size = g.MeasureString(s, f);
            using (SolidBrush b = new SolidBrush(c))
                g.DrawString(s, f, b, (w - size.Width) / 2, y);
        }

        // 幅 max に収まる最初の文字 (どれも入らなければ最後)
        private static Font FitFont(Graphics g, string s, int max, params Font[] fonts)
        {
            foreach (Font f in fonts)
                if (g.MeasureString(s, f).Width <= max) return f;
            return fonts[fonts.Length - 1];
        }

        // 中央にそろえて書く。まず 1 行に収まる文字 (大きい順)、どれも入らなければ 2 行に分けて試す。使った高さを返す
        private int CenterFit(Graphics g, string s, Color c, int y, int w, params Font[] fonts)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int max = w - U(16);
            foreach (Font f in fonts)
                if (g.MeasureString(s, f).Width <= max) { Center(g, s, f, c, y, w); return H(f); }
            foreach (Font f in fonts)
            {
                string a, b;
                Split(s, out a, out b);
                if (g.MeasureString(a, f).Width <= max && g.MeasureString(b, f).Width <= max)
                {
                    Center(g, a, f, c, y, w);
                    Center(g, b, f, c, y + H(f), w);
                    return H(f) * 2;
                }
            }
            Font last = fonts[fonts.Length - 1];
            Center(g, s, last, c, y, w);
            return H(last);
        }

        // 真ん中に近い区切り (空白・括弧の前・読点の後) で 2 つに分ける。無ければ真ん中で
        private static void Split(string s, out string a, out string b)
        {
            int mid = s.Length / 2, best = -1;
            for (int i = 1; i < s.Length; i++)
            {
                char ch = s[i], pv = s[i - 1];
                bool ok = ch == ' ' || ch == '(' || ch == '（' || pv == '、' || pv == '。' || pv == ')';
                if (ok && (best < 0 || Math.Abs(i - mid) < Math.Abs(best - mid))) best = i;
            }
            int at = best > 0 ? best : mid;
            a = s.Substring(0, at).Trim();
            b = s.Substring(at).Trim();
        }
    }
}
