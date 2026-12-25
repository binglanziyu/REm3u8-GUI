// =====================================================================
//  UI\MainForm.Queue.cs — 左侧任务队列（分栏 + 今日/历史 + 批量删除）
//  左栏是可拖动宽度的任务队列，右栏是原来的单任务界面（日志、参数等）。
//  队列项统一走 JobStore：今日队列 / 历史任务两个页签、双击打开、右键删文件、
//  垃圾桶批量删除（序号变勾选框），单个与批量删除都要二次确认。
// =====================================================================
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Rem.Core;
using Rem.Engine;
using Rem.Services;

namespace Rem.UI
{
    public sealed partial class MainForm : Form
    {
        // ---- 分栏尺寸（96dpi 设计值）----
        private const int QueueMinW = 156;
        private const int QueueMaxW = 430;
        private const int QueueDefaultW = 236;
        private const int SplitW = 6;
        private const int RightW = 504;     // 右栏宽度沿用旧窗口宽度，布局一行没改
        private const int MainH = 732;

        private JobStore store;
        private JobList jobList;
        private Form queueWindow;           // 队列小窗本体：独立窗口，贴在主框左边，拖自己的边改宽度
        private Panel queueCard;
        private Panel queueSplit;
        private Panel rightHost;
        private Button btnQueueToggle;      // 主框上的「展开/收起队列」按钮
        private Panel queueHead;
        private Panel batchBar;
        private Label lbQSel;
        private Button btnQDel;
        private Button btnQCancel;
        private TrashButton btnTrash;
        private Label lbQToday;
        private Label lbQHist;

        private JobItem currentItem;        // 当前正在跑（或刚跑完）的队列项
        private bool showHistory;           // false = 今日队列，true = 历史任务
        private bool queueHold;             // 用户点了暂停：不自动推进队列
        private bool splitDragging;
        private int splitStartCursorX;      // 按下时鼠标屏幕 X（小窗移动不会影响屏幕坐标，天然无抖动）
        private int splitStartWidthPx;      // 按下时小窗像素宽度
        private bool queueHidden;           // 小窗被主框按钮收起来了
        private bool syncingQueueWindow;    // 主窗移动 → 同步小窗 → 又触发主窗 Move，这里断链
        private int queueWidth = QueueDefaultW;
        private int jobsSaveTicks;          // 队列落盘的节流计数（tick 100ms）
        private string lastEnsureId = "";   // 上一次自动滚动到的任务 id（避免每拍把用户翻页顶回去）

        // ========================= 构建 =========================
        /// <summary>左栏骨架：卡片 + 分隔条 + 右栏容器。在 BuildUi 里、四个分区之后调用。</summary>
        private void BuildQueueUi()
        {
            queueCard = new Panel();
            queueCard.BackColor = Theme.Card;
            queueCard.Paint += OnPaintQueueCard;

            queueHead = new Panel();
            queueHead.BackColor = Theme.Card;
            queueHead.Paint += OnPaintQueueHead;

            lbQToday = new Label();
            lbQToday.AutoSize = false;
            lbQToday.BackColor = Color.Transparent;
            lbQToday.Font = Theme.UiBold(9F);
            lbQToday.TextAlign = ContentAlignment.MiddleLeft;
            lbQToday.Cursor = Cursors.Hand;
            lbQToday.Click += OnTabToday;

            lbQHist = new Label();
            lbQHist.AutoSize = false;
            lbQHist.BackColor = Color.Transparent;
            lbQHist.Font = Theme.Ui(9F);
            lbQHist.TextAlign = ContentAlignment.MiddleLeft;
            lbQHist.Cursor = Cursors.Hand;
            lbQHist.Click += OnTabHistory;

            btnTrash = new TrashButton();
            btnTrash.Click += OnTrashClick;

            jobList = new JobList();
            jobList.ItemActivated += OnJobActivated;
            jobList.ItemMenu += OnJobMenu;
            jobList.DeleteRequested += OnJobDeleteKey;
            jobList.CheckedChanged += OnJobCheckedChanged;
            // 点任务 → 主界面下方显示这条任务的状态 / 产物 / 详细报错
            jobList.SelectionChanged += OnJobSelected;

            batchBar = new Panel();
            batchBar.BackColor = Theme.Field;
            batchBar.Visible = false;
            batchBar.Paint += OnPaintBatchBar;

            lbQSel = new Label();
            lbQSel.AutoSize = false;
            lbQSel.BackColor = Color.Transparent;
            lbQSel.Font = Theme.Ui(8.5F);
            lbQSel.ForeColor = Theme.TextDim;
            lbQSel.TextAlign = ContentAlignment.MiddleLeft;
            lbQSel.Text = "已选 0 项";

            btnQDel = new Button();
            btnQDel.Text = "删除";
            btnQDel.Click += OnBatchDelete;
            Theme.StyleButton(btnQDel, true);
            btnQDel.Height = S(24);

            btnQCancel = new Button();
            btnQCancel.Text = "取消";
            btnQCancel.Click += OnBatchCancel;
            Theme.StyleButton(btnQCancel, false);
            btnQCancel.Height = S(24);

            batchBar.Controls.Add(lbQSel);
            batchBar.Controls.Add(btnQDel);
            batchBar.Controls.Add(btnQCancel);

            queueHead.Controls.Add(lbQToday);
            queueHead.Controls.Add(lbQHist);
            queueHead.Controls.Add(btnTrash);

            queueCard.Controls.Add(queueHead);
            queueCard.Controls.Add(jobList);
            queueCard.Controls.Add(batchBar);

            // 小窗本体：无边框的独立窗口，右缘贴着主框左边，左缘那条 6px 才是能拖的把手
            queueWindow = new Form();
            queueWindow.Text = "任务队列";
            queueWindow.FormBorderStyle = FormBorderStyle.None;
            queueWindow.ShowInTaskbar = false;
            queueWindow.StartPosition = FormStartPosition.Manual;
            queueWindow.BackColor = Theme.Bg;
            queueWindow.AutoScaleMode = AutoScaleMode.None;
            queueWindow.Font = Theme.Ui(9F);
            queueWindow.KeyPreview = true;
            queueWindow.ClientSize = new Size(S(QueueDefaultW), S(MainH));

            queueSplit = new Panel();
            queueSplit.BackColor = Theme.Bg;
            queueSplit.Cursor = Cursors.SizeWE;
            queueSplit.Paint += OnPaintSplit;
            queueSplit.MouseDown += OnSplitDown;
            queueSplit.MouseMove += OnSplitMove;
            queueSplit.MouseUp += OnSplitUp;
            queueSplit.MouseEnter += OnSplitEnter;
            queueSplit.MouseLeave += OnSplitLeave;

            queueWindow.Controls.Add(queueCard);
            queueWindow.Controls.Add(queueSplit);

            rightHost = new Panel();
            rightHost.BackColor = Theme.Bg;

            Controls.Add(rightHost);

            // 四个分区早就把自己摆到窗体上了：统一搬进右栏，坐标不用改
            ReparentRight();
            rightHost.SetBounds(0, 0, S(RightW), S(MainH));
            ClientSize = new Size(S(RightW), S(MainH));

            BuildQueueToggle();
            ApplyQueueWidth(QueueDefaultW);
            EnsureStore();
            UpdateQueueHead();

            // 小窗跟着主框走：主窗一移动就重新贴边；主窗关掉小窗一起收，进程不留残窗
            Shown += delegate (object s, EventArgs e) { if (!queueHidden) SetQueueVisible(true); };
            Move += delegate (object s, EventArgs e) { if (!syncingQueueWindow) SyncQueueWindow(); };
            Resize += delegate (object s, EventArgs e) { if (!syncingQueueWindow) SyncQueueWindow(); };
            FormClosed += delegate (object s, FormClosedEventArgs e) { CloseQueueWindow(); };
        }

        /// <summary>主框上的队列开关：压在工具行「高级设置」左侧，只用箭头表示开合方向。
        /// 工具行原有控件已整体右移让位（见 BuildLogCard），箭头本身居中且留内边距，字符不贴边。</summary>
        private void BuildQueueToggle()
        {
            btnQueueToggle = new Button();
            btnQueueToggle.Text = queueHidden ? QueueToggleGlyph(false) : QueueToggleGlyph(true);
            Theme.StyleButton(btnQueueToggle, false);
            btnQueueToggle.Size = new Size(S(QueueToggleW), S(26));
            btnQueueToggle.Font = Theme.Ui(8F);
            btnQueueToggle.TextAlign = ContentAlignment.MiddleCenter;
            // 文字避让：按钮内部左右各留 4px 内边距，箭头字符不会贴到描边
            btnQueueToggle.Padding = new Padding(S(4), 0, S(4), 0);
            btnQueueToggle.TabStop = false;
            btnQueueToggle.Click += OnQueueToggle;
            btnQueueToggle.AccessibleName = "btnQueueToggle";

            btnQueueToggle.Location = new Point(S(QueueToggleX), S(244));
            Controls.Add(btnQueueToggle);
            // rightHost 是本轮更早加入的容器控件，必须把它压回下层，否则箭头会被右栏盖住
            btnQueueToggle.BringToFront();
        }

        /// <summary>箭头字形：展开显示「◀」（点击收起），收起显示「▶」（点击展开）</summary>
        private static string QueueToggleGlyph(bool visible)
        {
            return visible ? "◀" : "▶";
        }

        /// <summary>开合按钮的尺寸与位置（客户区设计坐标，紧贴工具行左沿）。</summary>
        internal const int QueueToggleW = 24;
        internal const int QueueToggleX = 8;

        /// <summary>首次进入队列界面时建 store 并把上次的队列读回来（左栏宽度也一起恢复）</summary>
        private void EnsureStore()
        {
            if (store != null) return;
            try { store = JobStore.Load(log); }
            catch (Exception ex) { Note.Swallow("Queue:Load", ex); store = new JobStore(); }
            // P1-10：把「这条是否正被槽位占着」注入 JobStore。
            // 之后所有裁剪（TrimToLimit，含 Save 里的隐式调用）都会跳过占用项，
            // 不会再出现「JobItem 被裁掉、后台槽还在跑」的孤儿任务。
            store.BusyCheck = ItemBusy;
            int w = store.QueueWidth;
            if (w < QueueMinW || w > QueueMaxW) w = QueueDefaultW;
            queueHidden = !store.QueueOpen;      // 上次收起来的话，这次启动也保持收起
            ApplyQueueWidth(w);
            if (btnQueueToggle != null) btnQueueToggle.Text = QueueToggleGlyph(!queueHidden);
            RefreshQueue();
        }

        /// <summary>把窗体上其余控件搬进右栏容器（右栏原点与旧窗口原点一致，位置全都不用动）</summary>
        private void ReparentRight()
        {
            if (rightHost == null) return;
            List<Control> move = new List<Control>();
            for (int i = 0; i < Controls.Count; i++)
            {
                Control c = Controls[i];
                if (c == null || c == rightHost || c == queueWindow) continue;
                move.Add(c);
            }
            for (int i = 0; i < move.Count; i++)
            {
                Controls.Remove(move[i]);
                rightHost.Controls.Add(move[i]);
            }
        }

        private void OnPaintQueueCard(object sender, PaintEventArgs e)
        {
            Rectangle r = queueCard.ClientRectangle;
            using (Pen p = new Pen(Theme.Border))
                e.Graphics.DrawRectangle(p, 0, 0, r.Width - 1, r.Height - 1);
        }

        private void OnPaintSplit(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int cx = queueSplit.ClientSize.Width / 2;
            int cy = queueSplit.ClientSize.Height / 2;
            using (SolidBrush b = new SolidBrush(Theme.Border))
            {
                for (int i = -2; i <= 2; i++)
                    g.FillRectangle(b, new Rectangle(cx - S(1), cy + i * S(4), S(2), S(2)));
            }
        }

        private void OnSplitEnter(object sender, EventArgs e)
        {
            queueSplit.BackColor = Theme.Field;
        }

        private void OnSplitLeave(object sender, EventArgs e)
        {
            if (!splitDragging) queueSplit.BackColor = Theme.Bg;
        }

        private static void DbgSplit(string t)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ui_dbg.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + t + "\r\n"); }
            catch (Exception ex) { Rem.Core.Note.Swallow("Queue.DbgSplit", ex); }
        }

        private void OnSplitDown(object sender, MouseEventArgs e)
        {
            DbgSplit("down btn=" + e.Button + " x=" + e.X + " w=" + queueSplit.Width);
            if (e.Button != MouseButtons.Left) return;
            splitDragging = true;
            splitStartCursorX = Cursor.Position.X;
            splitStartWidthPx = S(queueWidth);
            queueSplit.Capture = true;           // 不捕获的话鼠标一离开 6px 条就收不到 Move，拖不动
            queueSplit.BackColor = Theme.Field;
        }

        private void OnSplitMove(object sender, MouseEventArgs e)
        {
            if (!splitDragging) return;
            // 拖的是小窗自己的左缘：光标左移 = 小窗变宽。全程只用屏幕坐标，
            // 小窗随拖动挪位置也不会回来污染计算（原来那套 ClientSize 反算就是在这里抖的）
            int px = splitStartWidthPx + (splitStartCursorX - Cursor.Position.X);
            ApplyQueueWidth((int)Math.Round(px * 96.0 / Math.Max(1, dpi)));
        }

        private void OnSplitUp(object sender, MouseEventArgs e)
        {
            if (!splitDragging) return;
            splitDragging = false;
            queueSplit.Capture = false;
            queueSplit.BackColor = Theme.Bg;
            if (store != null)
            {
                store.QueueWidth = queueWidth;
                MarkJobsDirtyUrgent();
            }
        }

        /// <summary>主框按钮：展开 / 收起左侧队列小窗</summary>
        private void OnQueueToggle(object sender, EventArgs e)
        {
            DbgSplit("toggle click hidden=" + queueHidden);
            SetQueueVisible(queueHidden);
        }

        /// <summary>开关小窗。主框尺寸与位置一律不动，动的只有小窗自己</summary>
        private void SetQueueVisible(bool visible)
        {
            if (queueWindow == null || queueWindow.IsDisposed) return;
            queueHidden = !visible;
            if (visible)
            {
                if (queueWindow.Owner == null)
                {
                    // 有 Owner 才会跟着主窗最小化一起收起来，也才能始终浮在主框之上
                    try { queueWindow.Owner = this; } catch (Exception __ex) { Note.Swallow(__ex); }
                }
                SyncQueueWindow();
                queueWindow.Show();
                queueWindow.BringToFront();
            }
            else
            {
                queueWindow.Hide();
            }
            if (btnQueueToggle != null) btnQueueToggle.Text = QueueToggleGlyph(visible);
            if (tip != null && btnQueueToggle != null)
                tip.SetToolTip(btnQueueToggle, visible ? "收起任务队列" : "展开任务队列");
            if (store != null)
            {
                store.QueueOpen = visible;
                SaveJobsDebounced();
            }
        }

        /// <summary>把小窗贴到主框左侧：右缘对齐主框客户区左沿，上下与客户区齐平</summary>
        private void SyncQueueWindow()
        {
            if (queueWindow == null || queueHidden || queueWindow.IsDisposed) return;
            if (WindowState != FormWindowState.Normal) return;   // 最小化时主窗坐标是假的，别把小窗甩飞
            int wPx = S(queueWidth);
            int hPx = ClientSize.Height;
            if (hPx <= 0) hPx = S(MainH);
            Point origin;
            try { origin = PointToScreen(Point.Empty); }
            catch (Exception __ex) { Note.Swallow(__ex); return; }

            int x = Left - wPx;                  // 右缘贴主框窗口外沿，不压住主框边框
            int y = origin.Y;
            // 小窗会被挤出屏幕左沿时，把主框整体右移一点兜住（靠标志位断开 Move 递归）
            try
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (x < wa.Left)
                {
                    syncingQueueWindow = true;
                    try { Left += wa.Left - x; }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                    finally { syncingQueueWindow = false; }
                    origin = PointToScreen(Point.Empty);
                    x = Left - wPx;
                    y = origin.Y;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            queueWindow.SetBounds(x, y, wPx, hPx);
            queueSplit.SetBounds(0, 0, S(SplitW), hPx);
            queueCard.SetBounds(S(SplitW), 0, Math.Max(S(QueueMinW) - S(SplitW), wPx - S(SplitW)), hPx);
            LayoutQueuePanel();
            DbgSplit("sync w=" + wPx + " at=" + x + "," + y + " h=" + hPx);
        }

        private void CloseQueueWindow()
        {
            try
            {
                if (queueWindow != null && !queueWindow.IsDisposed) queueWindow.Close();
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>改小窗宽度（拖小窗左缘或恢复上次宽度都走这里）：只动小窗，主框纹丝不动</summary>
        private void ApplyQueueWidth(int designW)
        {
            if (designW < QueueMinW) designW = QueueMinW;
            if (designW > QueueMaxW) designW = QueueMaxW;
            queueWidth = designW;
            DbgSplit("apply design=" + designW + " hidden=" + queueHidden);

            if (queueWindow != null && !queueWindow.IsDisposed)
            {
                int hPx = queueWindow.ClientSize.Height;
                if (hPx <= 0) hPx = S(MainH);
                queueWindow.ClientSize = new Size(S(designW), hPx);
            }
            SyncQueueWindow();
        }

        /// <summary>左栏内部排版：页签行 + 列表 + （批量模式下的）底部操作条</summary>
        private void LayoutQueuePanel()
        {
            if (queueCard == null) return;
            int w = queueCard.ClientSize.Width;
            int h = queueCard.ClientSize.Height;
            int headH = S(36);
            int barH = batchBar.Visible ? S(36) : 0;
            int pad = S(1);

            queueHead.SetBounds(pad, pad, w - pad * 2, headH);

            int tabW = Math.Max(S(56), (queueHead.ClientSize.Width - S(28)) / 2);
            lbQToday.SetBounds(S(6), 0, tabW, headH);
            lbQHist.SetBounds(S(6) + tabW, 0, tabW, headH);
            btnTrash.SetBounds(queueHead.ClientSize.Width - S(24), S(6), S(20), S(20));

            int listTop = pad + headH;
            int listH = h - listTop - barH - pad;
            if (listH < S(40)) listH = S(40);
            jobList.SetBounds(pad, listTop, w - pad * 2, listH);

            if (barH > 0)
            {
                batchBar.SetBounds(pad, h - barH - pad, w - pad * 2, barH);
                int innerW = batchBar.ClientSize.Width;
                int innerH = batchBar.ClientSize.Height;
                int delW = S(52);
                int cancelW = S(44);
                btnQCancel.SetBounds(innerW - cancelW - S(6), (innerH - btnQCancel.Height) / 2, cancelW, btnQCancel.Height);
                btnQDel.SetBounds(innerW - cancelW - delW - S(12), (innerH - btnQDel.Height) / 2, delW, btnQDel.Height);
                lbQSel.SetBounds(S(8), 0, Math.Max(S(30), innerW - cancelW - delW - S(26)), innerH);
            }
            DbgSplit("layout barVis=" + batchBar.Visible + " bar=" + batchBar.Bounds + " list=" + jobList.Bounds + " card=" + queueCard.ClientSize);
        }

        private void OnPaintQueueHead(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = queueHead.ClientSize.Width;
            int h = queueHead.ClientSize.Height;
            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, S(4), h - 1, w - S(4), h - 1);

            // 当前页签下面一道亮线，一眼知道在看今日还是历史
            int tabW = lbQToday.Width;
            int x = showHistory ? lbQHist.Left : lbQToday.Left;
            using (SolidBrush b = new SolidBrush(Theme.AccentLight))
                g.FillRectangle(b, new Rectangle(x + S(2), h - S(2), Math.Max(S(20), tabW - S(8)), S(2)));

        }

        private void OnPaintBatchBar(object sender, PaintEventArgs e)
        {
            using (Pen p = new Pen(Theme.Border))
                e.Graphics.DrawRectangle(p, 0, 0, batchBar.ClientSize.Width - 1, batchBar.ClientSize.Height - 1);
        }

        // ========================= 页签 =========================
        private void OnTabToday(object sender, EventArgs e)
        {
            showHistory = false;
            UpdateQueueHead();
            RefreshQueue();
        }

        private void OnTabHistory(object sender, EventArgs e)
        {
            showHistory = true;
            UpdateQueueHead();
            RefreshQueue();
        }

        private void UpdateQueueHead()
        {
            if (lbQToday == null) return;
            lbQToday.Text = "今日队列";
            lbQHist.Text = "历史任务";
            lbQToday.ForeColor = showHistory ? Theme.Dim : Theme.Text;
            lbQHist.ForeColor = showHistory ? Theme.Text : Theme.Dim;
            lbQToday.Font = showHistory ? Theme.Ui(8.5F) : Theme.UiBold(8.5F);
            lbQHist.Font = showHistory ? Theme.UiBold(8.5F) : Theme.Ui(8.5F);
            queueHead.Invalidate();
        }

        // ========================= 数据刷新 =========================
        private void RefreshQueue()
        {
            if (jobList == null || store == null) return;
            List<JobItem> list = showHistory ? store.HistoryList() : store.TodayList();
            jobList.Items = list;
            jobList.BatchMode = jobList.BatchMode;   // 触发一次重绘（勾选项失效清理在 Items 里做）
            if (currentItem != null && currentItem.IsRunning && !showHistory)
                jobList.EnsureVisible(currentItem.Id);
        }

        // ------------------------------------------------------------
        //  P2-8：落盘节流统一走「脏标记 + 合并 + 无变化不写」
        //  原来暂停 / 取消 / 失败等关键路径直接调 SaveJobsNow()，而 JobStore.Save 是
        //  「整份 jobs.json 序列化 + 抢独占锁 + 写唯一 tmp + MoveAtomic」的重活，
        //  取消一批任务时会连着调好几次，UI 线程被落盘掐住（杀软环境下更明显）。
        //  现在：
        //    · 所有状态变更路径只置脏标记 + 指定最迟几拍后落盘，本身不碰磁盘；
        //    · OnQueueTick 每拍 FlushJobsSave()，把同一批变更合并成一次写；
        //    · JobStore.Save 内部再做一次状态指纹比对，内容没变就整次跳过（等于「无增量不写」）；
        //    · 真正必须当场写完的只有关窗/退出（Job.Shutdown 仍直接调 SaveJobsNow）。
        // ------------------------------------------------------------
        private volatile bool jobsDirty = false;

        private void SaveJobsDebounced()
        {
            jobsDirty = true;
            jobsSaveTicks = 5;   // 0.5 秒后合并落盘，避免拖动 / 连续状态变化时反复写盘
        }

        /// <summary>
        /// 关键状态变更（暂停 / 取消 / 失败 / 完成 / 删除）用：置脏并要求下一拍就落盘。
        /// 仍然是异步合并，不会在调用线程上做磁盘 IO。
        /// </summary>
        private void MarkJobsDirtyUrgent()
        {
            jobsDirty = true;
            jobsSaveTicks = 1;
        }

        /// <summary>同步落盘：只在关窗 / 退出这类「必须当场写完」的路径调用。</summary>
        private void SaveJobsNow()
        {
            jobsDirty = false;
            jobsSaveTicks = 0;
            if (store == null) return;
            store.Save(log);
        }

        private void FlushJobsSave()
        {
            if (jobsSaveTicks <= 0)
            {
                jobsSaveTicks = 0;
                return;
            }
            jobsSaveTicks--;
            // 只有真的脏了才写：连续 tick 里没变化就不该反复序列化整份队列
            if (jobsSaveTicks == 0 && jobsDirty) SaveJobsNow();
        }

        // ========================= 入队与调度 =========================
        /// <summary>把刚校验通过的链接排进队列；空闲就立刻开跑，忙就等着</summary>
        private void EnqueueJob(string url, string dir, string exe, string ff)
        {
            if (store == null)
            {
                store = new JobStore();
                store.QueueWidth = queueWidth;
            }
            JobItem it = new JobItem();
            it.Id = Guid.NewGuid().ToString("N");
            it.Url = url;
            it.Dir = dir;
            it.Name = txtName.Text.Trim();
            it.State = JobState.Queued;
            it.Created = DateTime.Now;
            store.Items.Add(it);
            store.TrimToLimit(ItemBusy);   // P1-10：裁剪时跳过正被槽位占着的任务

            int pos = QueuePositionOf(it);
            log.Info(">> 已加入队列（第 " + pos + " 位）：" + it.DisplayName);
            SetStatus("已加入队列（第 " + pos + " 位）", Theme.Accent);
            queueHold = false;
            showHistory = false;
            UpdateQueueHead();
            RefreshQueue();
            SaveJobsDebounced();
            TryAdvanceQueue();
        }

        private int QueuePositionOf(JobItem it)
        {
            List<JobItem> today = store.TodayList();
            int pos = 0;
            for (int i = 0; i < today.Count; i++)
            {
                JobItem t = today[i];
                if (t == null) continue;
                if (t.IsActive) pos++;
                if (t == it) return Math.Max(pos, 1);
            }
            return Math.Max(pos, 1);
        }

        /// <summary>
        /// 队列推进：按并发上限补位——前台空着就先给前台（预检 / 自动补片 / 横幅都在那条链路上），
        /// 其余名额交给后台槽并行跑；MaxParallel=1 时等价于老的串行队列。
        /// 取项时跳过「落盘身份已被别的活任务占住」的那条，避免头部撞名把空着的槽位一起堵死（P0-1 止血）。
        /// </summary>
        private void TryAdvanceQueue()
        {
            if (store == null) return;
            if (queueHold) return;
            // P1-2：前台正在线程池上补片，队列先别推进——补片成功会立刻在同一份参数上续跑，
            // 这时插进下一条会跟它抢同一个临时分片目录
            if (patchBusy) return;
            int limit = MaxParallel;
            for (int guard = 0; guard < limit + 4; guard++)
            {
                if (RunningCount >= limit) return;
                JobItem next = FirstQueuedRunnable();
                if (next == null) return;
                if (state == RunState.Idle)
                {
                    StartItem(next);
                    // StartItem 只有真起来了才会把状态改成 Running / Precheck；还是 Queued 说明这条没接住
                    //（链接为空、引擎缺失、或撞名退回队列），本拍不再往下补位，交给下一拍重试，
                    // 否则同一个循环里会对着同一条来回起跑
                    if (next.IsQueued || next.IsRunning) return;
                }
                else
                {
                    string tmp = next.ResumeWanted ? ResumeTmpOf(next) : "";
                    next.ResumeWanted = false;
                    if (!StartBg(next, tmp)) return;
                }
            }
        }

        private JobItem FirstQueued()
        {
            List<JobItem> today = store.TodayList();
            for (int i = 0; i < today.Count; i++)
            {
                if (today[i] != null && today[i].IsQueued) return today[i];
            }
            return null;
        }

        /// <summary>
        /// 队首可起跑的项：跳过「目录+任务名」已被别的活任务占住的那条（P0-1 止血），其余照旧按今日顺序取。
        /// 这里只做探测、不消费 ResumeWanted——真正的判定在 StartBg / StartItem 里用真实续传目录再做一次。
        /// </summary>
        private JobItem FirstQueuedRunnable()
        {
            List<JobItem> today = store.TodayList();
            for (int i = 0; i < today.Count; i++)
            {
                JobItem it = today[i];
                if (it == null || !it.IsQueued) continue;
                string dir = it.Dir;
                if (string.IsNullOrEmpty(dir)) dir = DefaultSaveDir();
                if (OutputBusy(it, dir, ArgBuilder.ResolveName(dir, it.Name, it.Url, false))) continue;
                return it;
            }
            return null;
        }

        /// <summary>启动一个队列项：参数灌回输入框、重置补片状态机，然后走原有的预检 / 启动链路</summary>
        private void StartItem(JobItem it)
        {
            if (it == null || state != RunState.Idle) return;

            if (string.IsNullOrEmpty(it.Url))
            {
                FailItem(it, "链接为空");
                return;
            }
            string exe = ResolveEngineExe();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                FailItem(it, "引擎缺失");
                log.Err("未找到 N_m3u8DL-RE.exe，队列暂停推进");
                SetStatus("引擎缺失", Theme.Red);
                queueHold = true;
                return;
            }
            string ff = AppPaths.FindTool(AppPaths.FFmpegName);
            string dir = it.Dir;
            if (string.IsNullOrEmpty(dir)) dir = DefaultSaveDir();
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                Rem.Core.Note.Swallow("Queue:创建保存目录失败", ex);
                FailItem(it, "保存目录不可写：" + ex.Message);
                return;
            }

            // 右键「继续下载」置的续传标记：起跑时一次性消费掉，之后不再复用
            string resumeTmp = it.ResumeWanted ? ResumeTmpOf(it) : "";

            // P0-1 止血：前台也要抢「保存目录 + 实际任务名」——前台在跑时后台槽可能还在下同名任务。
            // 撞上就原样退回队列（ResumeWanted 都还没消费），等对方跑完下一拍再起跑。
            string claimName = ArgBuilder.ResolveName(dir, it.Name, it.Url, resumeTmp.Length > 0);
            if (OutputBusy(it, dir, claimName))
            {
                WarnOutputBusy(it, dir, claimName);
                return;
            }

            it.ResumeWanted = false;

            // 每次起跑都清一次自动补片状态，别把上一条任务的接续标记带过来
            // （第 11 项：新增状态一并纳入——patchStage 用枚举本名而不是字面量 0，
            //   patchTopUp 是第 4 项新加的累计顶替片数，不清会把上一条任务的顶替片数带进本条成功横幅）
            patchStage = PatchStage.Idle;
            patchTopUp = 0;
            fgRestartCount = 0;
            fgNextRestartAt = DateTime.MinValue;
            sawJobFailed = false;
            decryptHintShown = false;
            sawAuthFailed = false;
            authHintShown = false;
            lastName = "";
            lastTmp = "";

            // P0-7 起跑即腾空：本条任务的落盘参数已全部锁定（it.Url / it.Dir / claimName），
            // 输入框不再跟着队列项走——旧实现无条件把 txtUrl/txtDir/txtName 灌回输入框，
            // 队列往前推一拍就把用户正在为「下一条」粘贴的链接顶掉。
            // 现在只清「内容就是本条参数」的那几栏，用户立刻能输入下一条；目录框保留不动
            // （下一条大概率还用同一个目录，EnqueueJob 计算目录也是取它）。
            // 注意：链接为空 / 引擎缺失 / 目录不可写 / 同名退回队列这几条都在上面就返回了，
            // 走不到这里，输入框一点没动，用户粘贴的内容也不会丢。
            ClearComposerForRun(it.Url, it.Name);

            it.State = JobState.Running;
            it.Pct = 0;
            it.Speed = "";
            it.Err = "";
            it.Post = false;
            it.Phase = 0;
            it.Dir = dir;
            currentItem = it;

            // P3-5：前台任务开口入账（对账表 / 耗时账本的起点）
            obsFgId = it.Id == null ? "" : it.Id;
            ObsStart(obsFgId, it.DisplayName, "前台");

            CollectConfig();
            SaveConfig();
            if (state == RunState.Idle) log.OpenFile(Path.Combine(AppPaths.LogDir, "gui_" + DateTime.Now.ToString("yyyyMMdd") + ".log"));

            RefreshQueue();
            SaveJobsDebounced();

            if (resumeTmp.Length > 0)
            {
                // 续传：跳过预检直接接着下（预检会把清单从头摸一遍，白等十几秒）
                log.Info(">> 续传起跑：" + it.DisplayName);
                BeginRun(null, it.Url, dir, exe, ff, resumeTmp);
            }
            else if (cfg != null && cfg.Smart && !cfg.SkipDownload && !IsSocksProxy(cfg.Proxy))
            {
                StartPrecheck(it.Url, dir, exe, ff);
            }
            else
            {
                BeginRun(null, it.Url, dir, exe, ff, "");
            }
        }

        /// <summary>
        /// P0-7：起跑时腾空输入框。只清「内容就是本条参数」的那一栏——
        /// 队列里排在后面的项起跑时，用户可能已经在为下一条敲链接或名字（B），
        /// 那部分绝不能动，否则等于把「起跑顶掉用户输入」换个形态再来一遍。
        /// 名称栏只在输入框内容与队列项名字一致时才清，用户自拟的新名字不会被误删。
        /// </summary>
        private void ClearComposerForRun(string url, string name)
        {
            string wantUrl = Safe.UrlFirst(url == null ? "" : url);
            string curUrl = Safe.UrlFirst(txtUrl.Text);
            if (wantUrl.Length > 0 && curUrl.Length > 0 &&
                string.Equals(curUrl, wantUrl, StringComparison.OrdinalIgnoreCase))
            {
                txtUrl.Text = "";
            }
            string wantName = name == null ? "" : name.Trim();
            if (wantName.Length > 0 &&
                string.Equals(txtName.Text.Trim(), wantName, StringComparison.OrdinalIgnoreCase))
            {
                txtName.Text = "";
            }
        }

        /// <summary>
        /// P0-7：未真正起跑的路径（预检未通过 / 预检取消 / 选清晰度取消 / 引擎启动失败）
        /// 把腾空掉的链接与名字原样放回输入框，用户已粘贴的内容不丢。
        /// 只填空框：用户已经重新粘了新任务时绝不覆盖。
        /// </summary>
        private void RestoreComposer(string url, string name)
        {
            if (!string.IsNullOrEmpty(url) && txtUrl.Text.Trim().Length == 0) txtUrl.Text = url;
            string n = name == null ? "" : name.Trim();
            if (n.Length > 0 && txtName.Text.Trim().Length == 0) txtName.Text = n;
        }

        private void FailItem(JobItem it, string reason)
        {
            if (it == null) return;
            it.State = JobState.Fail;
            it.Err = reason == null ? "" : reason;
            it.Finished = DateTime.Now;
            if (currentItem == it) currentItem = null;
            RefreshQueue();
            SaveJobsDebounced();
        }

        /// <summary>心跳（OnTick 里每拍调用）：同步运行进度、推进队列、给列表做脉动动画</summary>
        private void OnQueueTick()
        {
            if (jobList == null || store == null)
            {
                FlushJobsSave();
                return;
            }

            TickBg();
            JobItem it = currentItem;
            if (it != null && it.IsRunning && state == RunState.Running)
            {
                it.Pct = prog.PercentInt;
                it.Speed = prog.Speed;
                it.Post = jobPhase == JobPhase.Post;
                it.Phase = indetPhase;
            }

            if (!queueHold) TryAdvanceQueue();

            // P3-5：约 30 秒对一次账——有活动任务才输出，吊死的任务会以「未闭合」出现在 diag 里
            ObsDumpTick();

            jobList.SetPhase(indetPhase);
            // 只在目标任务换了才滚动一次：每拍都滚会把用户手动翻的页顶回去
            string ensureId = (it != null && it.IsRunning) ? it.Id : "";
            if (ensureId.Length > 0 && ensureId != lastEnsureId) jobList.EnsureVisible(ensureId);
            lastEnsureId = ensureId;
            FlushJobsSave();
        }

        /// <summary>任务收尾：更新队列项结论（成功 / 失败 / 暂停），供 Job.Complete 调用</summary>
        private void FinishCurrentItem(bool ok, string reason)
        {
            JobItem it = currentItem;
            if (it == null || store == null) return;

            if (ok)
            {
                it.State = JobState.Done;
                it.Pct = 100;
                it.Speed = "";
                it.Post = false;
                it.Err = "";
                it.ErrDetail = "";
                string p = FindProduct(it);
                if (p.Length > 0)
                {
                    it.Path = p;
                    try
                    {
                        FileInfo fi = new FileInfo(p);
                        if (fi.Exists) it.Size = fi.Length;
                    }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                }
            }
            else
            {
                it.State = JobState.Fail;
                it.Err = reason == null ? "" : reason;
                if (reason != "已取消" && string.IsNullOrEmpty(it.ErrDetail))
                    it.ErrDetail = ReadErrTail(lastReLog, 16);
                it.Pct = Math.Max(0, prog.PercentInt);
                it.Speed = "";
            }
            it.Finished = DateTime.Now;
            currentItem = null;
            RefreshQueue();
            MarkJobsDirtyUrgent();
        }

        /// <summary>暂停时把当前项标成「暂停」，并停住队列（不自动跑下一条）</summary>
        private void MarkCurrentStopped()
        {
            JobItem it = currentItem;
            if (it == null) return;
            it.State = JobState.Stopped;
            it.Pct = Math.Max(0, prog.PercentInt);
            it.Speed = "";
            it.Finished = DateTime.Now;
            queueHold = true;
            RefreshQueue();
            MarkJobsDirtyUrgent();
        }

        /// <summary>「继续」时把当前项（或最后一条失败/暂停项）拉回运行态，免得队列里停在旧结论上</summary>
        private void ResumeQueueItem()
        {
            if (store == null) return;
            JobItem it = currentItem;
            if (it == null)
            {
                List<JobItem> today = store.TodayList();
                for (int i = today.Count - 1; i >= 0; i--)
                {
                    JobItem c = today[i];
                    if (c != null && (c.State == JobState.Fail || c.State == JobState.Stopped)) { it = c; break; }
                }
                currentItem = it;
            }
            if (it == null) return;
            it.State = JobState.Running;
            it.Finished = DateTime.MinValue;
            it.Err = "";
            it.Post = false;
            queueHold = false;
            RefreshQueue();
        }

        // ========================= 产物路径 =========================
        /// <summary>按任务名回找产物文件（引擎可能落 .mp4/.mkv/.ts 等），找不到返回空串</summary>
        private string FindProduct(JobItem it)
        {
            if (it == null) return "";
            string dir = it.Dir;
            string name = it.Name;
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return "";
            try
            {
                if (!Directory.Exists(dir)) return "";
                string[] prefer = new string[] { ".mp4", ".mkv", ".flv", ".mov", ".webm", ".ts", ".m4a", ".mp3", ".aac" };
                for (int i = 0; i < prefer.Length; i++)
                {
                    string p = Path.Combine(dir, name + prefer[i]);
                    if (File.Exists(p) && new FileInfo(p).Length > 0) return p;
                }
                // 名字被引擎改过（加时间戳 / 后缀）时，按前缀兜底找最新的一个
                string[] files = Directory.GetFiles(dir);
                string best = "";
                DateTime bestAt = DateTime.MinValue;
                for (int i = 0; i < files.Length; i++)
                {
                    string f = files[i];
                    string baseName = Path.GetFileNameWithoutExtension(f);
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext == ".json" || ext == ".m3u8" || ext == ".mpd" || ext == ".log"
                        || ext == ".txt" || ext == ".tmp" || ext == ".part") continue;
                    if (baseName.Length < name.Length) continue;
                    if (string.Compare(baseName, 0, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                    DateTime at = File.GetLastWriteTime(f);
                    if (at > bestAt)
                    {
                        bestAt = at;
                        best = f;
                    }
                }
                return best;
            }
            catch (Exception __ex)
            {
                Note.Swallow(__ex);
                return "";
            }
        }

        private string ResumePathOf(JobItem it)
        {
            try
            {
                if (it == null) return "";
                if (string.IsNullOrEmpty(it.Dir) || string.IsNullOrEmpty(it.Name)) return "";
                // P0-1 根治：新口径为 <名字>.<id8>.resume.json；旧版 <名字>.resume.json
                // 仍要能被认出（用户历史里存在），所以「哪个存在用哪个」，都不存在时返回新口径路径。
                string withId = Path.Combine(it.Dir, TmpGuard.NameWithId(it.Name, it.Id) + ".resume.json");
                if (File.Exists(withId)) return withId;
                string legacy = Path.Combine(it.Dir, it.Name + ".resume.json");
                if (File.Exists(legacy)) return legacy;
                return withId;
            }
            catch (Exception __ex)
            {
                Note.Swallow(__ex);
                return "";
            }
        }

        // ========================= 双击打开 / 右键菜单 =========================
        private void OnJobActivated(string id)
        {
            JobItem it = store == null ? null : store.ById(id);
            if (it == null) return;

            string p = it.Path;
            if (string.IsNullOrEmpty(p) || !File.Exists(p))
            {
                p = FindProduct(it);
                if (p.Length > 0) it.Path = p;
            }
            if (string.IsNullOrEmpty(p) || !File.Exists(p))
            {
                SetStatus("文件不存在，可能已被移动或删除", Theme.Orange);
                log.Warn(">> 打开失败：找不到文件 " + (it.Path.Length > 0 ? it.Path : it.DisplayName));
                return;
            }
            try
            {
                // 交给系统按扩展名默认程序打开：视频走播放器，音频走播放器，其他走关联程序
                Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
                SetStatus("已用系统播放器打开：" + Path.GetFileName(p), Theme.Accent);
                log.Dim(">> 打开文件 " + p);
            }
            catch (Exception ex)
            {
                log.Err(">> 打开文件失败：" + ex.Message);
                SetStatus("打开失败：" + ex.Message, Theme.Red);
            }
        }

        private void OnJobDeleteKey(string id)
        {
            JobItem it = store == null ? null : store.ById(id);
            if (it == null) return;
            if (it.IsRunning)
            {
                SetStatus("正在下载的任务不能删除，请先暂停", Theme.Orange);
                return;
            }
            List<JobItem> one = new List<JobItem>();
            one.Add(it);
            AskDelete(one, false);
        }

        private void OnJobSelected(object sender, EventArgs e)
        {
            RefreshDetail();
        }

        /// <summary>右键「暂停下载」：前台走老的 OnStop（保留续传探测），后台槽直接停进程</summary>
        private void OnJobPause(JobItem it)
        {
            if (it == null) return;
            if (IsInBackground(it)) { PauseBg(it); return; }
            if (currentItem == it && (state == RunState.Running || state == RunState.Precheck))
            {
                OnStop();
                return;
            }
            SetStatus("这条任务没有在下载", Theme.Orange);
        }

        /// <summary>右键「继续下载」：只要还有残片就重新排进队列，由调度器按空槽起跑</summary>
        private void OnJobResume(JobItem it)
        {
            if (it == null || store == null) return;
            if (it.IsRunning)
            {
                SetStatus("这条任务还在下，不用继续", Theme.Orange);
                return;
            }
            if (!HasResume(it))
            {
                SetStatus("没有可续传的残片，右键「重新加入队列」从头下", Theme.Orange);
                return;
            }
            it.ResumeWanted = true;
            it.State = JobState.Queued;
            it.Finished = DateTime.MinValue;
            it.Err = "";
            it.ErrDetail = "";
            queueHold = false;
            log.Info(">> 已排入续传：" + it.DisplayName);
            SetStatus("已排入续传：" + it.DisplayName, Theme.Accent);
            RefreshQueue();
            SaveJobsDebounced();
            TryAdvanceQueue();
            RefreshDetail();
        }

        /// <summary>右键「取消任务」：停下载 + 作废续传，任务记「已取消」（残片目录不动，留给用户自己清）</summary>
        private void OnJobCancel(JobItem it)
        {
            if (it == null) return;
            string tip = "取消这条任务的下载？\r\n\r\n" + it.DisplayName
                + "\r\n\r\n续传信息会作废；已下的分片仍留在 .parts 目录里，需要空间可手动清理。";
            if (MessageBox.Show(this, tip, "取消任务", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            if (IsInBackground(it)) { CancelBg(it); return; }
            if (currentItem == it && (state == RunState.Running || state == RunState.Precheck))
            {
                CancelCurrent();
                return;
            }
            RemoveResumeFile(ResumePathOf(it));
            it.State = JobState.Fail;
            it.Err = "已取消";
            it.ErrDetail = "";
            it.Pct = 0;
            it.Speed = "";
            it.Finished = DateTime.Now;
            RefreshQueue();
            MarkJobsDirtyUrgent();
            RefreshDetail();
            log.Warn(">> 已取消：" + it.DisplayName);
            SetStatus("已取消：" + it.DisplayName, Theme.Orange);
            TryAdvanceQueue();
        }

        private void OnJobMenu(string id, Point screen)
        {
            JobItem it = store == null ? null : store.ById(id);
            if (it == null) return;

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.BackColor = Theme.Card;
            menu.ForeColor = Theme.Text;
            menu.Renderer = new DarkMenuRenderer();
            menu.ShowImageMargin = false;
            menu.Font = Theme.Ui(9F);

            string product = it.Path;
            if (string.IsNullOrEmpty(product) || !File.Exists(product)) product = FindProduct(it);
            bool hasFile = !string.IsNullOrEmpty(product) && File.Exists(product);

            ToolStripMenuItem miOpen = new ToolStripMenuItem("用系统播放器打开");
            miOpen.Enabled = hasFile;
            miOpen.Click += delegate { OnJobActivated(it.Id); };
            menu.Items.Add(miOpen);

            ToolStripMenuItem miFolder = new ToolStripMenuItem("打开所在文件夹");
            miFolder.Enabled = Directory.Exists(it.Dir);
            miFolder.Click += delegate { OpenFolder(it.Dir, hasFile ? product : ""); };
            menu.Items.Add(miFolder);

            ToolStripMenuItem miCopy = new ToolStripMenuItem("复制链接");
            miCopy.Click += delegate
            {
                try
                {
                    Clipboard.SetText(it.Url == null ? "" : it.Url);
                    SetStatus("链接已复制", Theme.Accent);
                }
                catch (Exception __ex) { Note.Swallow(__ex); }
            };
            menu.Items.Add(miCopy);

            // ---- 任务控制：暂停 / 继续 / 取消（老版本挤在底部那颗「暂停」按钮上，现已整体搬到这里）----
            bool runningNow = it.IsRunning;
            if (runningNow)
            {
                ToolStripMenuItem miPause = new ToolStripMenuItem(IsInBackground(it) ? "暂停（并行任务）" : "暂停下载");
                miPause.Click += delegate { OnJobPause(it); };
                menu.Items.Add(miPause);
            }
            if (!runningNow && HasResume(it))
            {
                ToolStripMenuItem miResume = new ToolStripMenuItem("继续下载（接着残片下）");
                miResume.Click += delegate { OnJobResume(it); };
                menu.Items.Add(miResume);
            }
            if (runningNow)
            {
                ToolStripMenuItem miCancel = new ToolStripMenuItem("取消任务");
                miCancel.ForeColor = Theme.Red;
                miCancel.Click += delegate { OnJobCancel(it); };
                menu.Items.Add(miCancel);
            }
            if (runningNow || HasResume(it)) menu.Items.Add(new ToolStripSeparator());

            if (!it.IsActive)
            {
                ToolStripMenuItem miAgain = new ToolStripMenuItem("重新加入队列");
                miAgain.Click += delegate { Requeue(it); };
                menu.Items.Add(miAgain);
            }

            // ---- 同时下载数：多任务并行上限（1 = 老的串行队列），点一下立即生效并补位 ----
            ToolStripMenuItem miPar = new ToolStripMenuItem("同时下载 " + MaxParallel + " 条");
            for (int n = 1; n <= 4; n++)
            {
                int pick = n;
                ToolStripMenuItem sub = new ToolStripMenuItem(n == 1 ? "1 条（串行）" : (n + " 条"));
                sub.Checked = store != null && Math.Max(1, Math.Min(4, store.MaxParallel)) == n;
                sub.Click += delegate
                {
                    if (store == null) return;
                    store.MaxParallel = pick;
                    MarkJobsDirtyUrgent();
                    log.Info(">> 同时下载数改为 " + pick + " 条");
                    SetStatus("同时下载数：" + pick + " 条", Theme.Accent);
                    TryAdvanceQueue();
                    RefreshDetail();
                };
                miPar.DropDownItems.Add(sub);
            }
            menu.Items.Add(miPar);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem miDel = new ToolStripMenuItem(hasFile ? "删除文件…" : "删除记录…");
            miDel.ForeColor = Theme.Red;
            // 正在下载的不许删：引擎还在往同一个产物/分片目录写，先暂停或取消再删
            miDel.Enabled = !runningNow;
            miDel.Click += delegate
            {
                List<JobItem> one = new List<JobItem>();
                one.Add(it);
                AskDelete(one, false);
            };
            menu.Items.Add(miDel);

            menu.Show(screen);
        }

        private void OpenFolder(string dir, string file)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    SetStatus("文件夹不存在", Theme.Orange);
                    return;
                }
                if (!string.IsNullOrEmpty(file) && File.Exists(file))
                    Process.Start("explorer.exe", "/select,\"" + file + "\"");
                else
                    Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                Note.Swallow(ex);
            }
        }

        private void Requeue(JobItem it)
        {
            if (it == null || store == null) return;
            JobItem copy = new JobItem();
            copy.Id = Guid.NewGuid().ToString("N");
            copy.Url = it.Url;
            copy.Name = it.Name;
            copy.Dir = it.Dir;
            copy.State = JobState.Queued;
            copy.Created = DateTime.Now;
            store.Items.Add(copy);
            showHistory = false;
            UpdateQueueHead();
            RefreshQueue();
            log.Info(">> 重新加入队列：" + copy.DisplayName);
            SetStatus("已重新加入队列", Theme.Accent);
            queueHold = false;
            TryAdvanceQueue();
            SaveJobsDebounced();
        }

        // ========================= 批量删除 =========================
        private void OnTrashClick(object sender, EventArgs e)
        {
            DbgSplit("trash click list=" + (jobList == null ? "null" : ("batch=" + jobList.BatchMode)) + " barVis=" + (batchBar == null ? "null" : batchBar.Visible.ToString()) + " checks=" + (jobList == null ? -1 : jobList.CheckedCount));
            if (jobList == null) return;
            if (!jobList.BatchMode)
            {
                jobList.BatchMode = true;
                batchBar.Visible = true;
                btnTrash.Active = true;
                LayoutQueuePanel();
                UpdateBatchBar();
                SetStatus("批量删除模式：勾选左侧方块后点「删除」", Theme.Orange);
                return;
            }
            // 已在批量模式：没勾选就退出，勾了就删
            if (jobList.CheckedCount == 0)
            {
                ExitBatchMode();
                return;
            }
            OnBatchDelete(sender, e);
        }

        private void OnJobCheckedChanged(object sender, EventArgs e)
        {
            UpdateBatchBar();
        }

        private void UpdateBatchBar()
        {
            if (lbQSel == null || jobList == null) return;
            int n = jobList.CheckedCount;
            lbQSel.Text = "已选 " + n + " 项";
            lbQSel.ForeColor = n > 0 ? Theme.Text : Theme.TextDim;
            if (btnQDel != null) btnQDel.Enabled = n > 0;
            if (btnTrash != null) btnTrash.Badge = n;
        }

        private void ExitBatchMode()
        {
            if (jobList == null) return;
            jobList.BatchMode = false;
            jobList.ClearChecks();
            batchBar.Visible = false;
            btnTrash.Active = false;
            btnTrash.Badge = 0;
            LayoutQueuePanel();
            SetStatus("已退出批量删除", Theme.TextDim);
        }

        /// <summary>
        /// 批量条上的「取消」（F-1 / P3-1）：对勾选的任务逐条执行真实取消——
        /// 后台槽停 Runner、前台走 CancelCurrent、还没起跑的只作废续传并记「已取消」。
        /// 老实现只调用 ExitBatchMode，按钮看着能点，实际上一个进程都没停。
        /// </summary>
        private void OnBatchCancel(object sender, EventArgs e)
        {
            if (store == null || jobList == null)
            {
                ExitBatchMode();
                return;
            }
            List<string> ids = jobList.CheckedIds;
            List<JobItem> picked = new List<JobItem>();
            for (int i = 0; i < ids.Count; i++)
            {
                JobItem it = store.ById(ids[i]);
                if (it == null) continue;
                picked.Add(it);
            }
            if (picked.Count == 0)
            {
                SetStatus("请先勾选要取消的任务", Theme.Orange);
                return;
            }

            int running = 0;
            for (int i = 0; i < picked.Count; i++)
            {
                if (IsInBackground(picked[i]) || picked[i] == currentItem) running++;
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("取消勾选的 ");
            sb.Append(picked.Count);
            sb.Append(" 项任务？");
            if (running > 0)
            {
                sb.Append("\r\n\r\n其中 ");
                sb.Append(running);
                sb.Append(" 条正在下载，会立即停止引擎。");
            }
            sb.Append("\r\n\r\n续传信息会作废；已下的分片仍留在 .parts 目录里，需要空间可手动清理。");
            if (MessageBox.Show(this, sb.ToString(), "批量取消", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            // 顺序有讲究：先收后台槽与排队项，最后才动前台那条。
            // CancelCurrent 会把 state 打回 Idle 并立刻推进队列，前台先取消的话队列会当场补进一条新任务，
            // 这里再把勾选项取消下去就容易连新起的那条一起停掉。
            JobItem fg = currentItem;
            bool fgHit = false;
            for (int i = 0; i < picked.Count; i++)
            {
                JobItem it = picked[i];
                if (it == null) continue;
                if (fg != null && it == fg && (state == RunState.Running || state == RunState.Precheck))
                {
                    fgHit = true;   // 前台那条挪到最后单独处理
                    continue;
                }
                CancelOne(it);
            }
            if (fgHit) CancelOne(fg);

            RefreshQueue();
            MarkJobsDirtyUrgent();
            RefreshDetail();
            ExitBatchMode();
            SetStatus("已取消 " + picked.Count + " 项任务", Theme.Orange);
            TryAdvanceQueue();
        }

        /// <summary>
        /// 批量取消里的单条取消：按「后台槽 / 前台 / 仅排队」三条不同收口路径处理，不再逐条弹确认（批量条已确认过）。
        /// 与右键单条取消 OnJobCancel 同一口径，只是把弹窗提到批量入口。
        /// </summary>
        private void CancelOne(JobItem it)
        {
            if (it == null) return;
            if (IsInBackground(it))
            {
                // 后台槽：Cancelling 标记已在 CancelBg 里置上，收尾时按「已取消」入账，不等失败判定
                if (CancelBg(it)) log.Warn(">> 批量取消：已请求停止并行任务 " + it.DisplayName);
                return;
            }
            if (it == currentItem && (state == RunState.Running || state == RunState.Precheck))
            {
                CancelCurrent();
                return;
            }
            // 还在排队、或已经结束：没有进程要停，只作废续传并记「已取消」
            RemoveResumeFile(ResumePathOf(it));
            it.State = JobState.Fail;
            it.Err = "已取消";
            it.ErrDetail = "";
            it.Pct = 0;
            it.Speed = "";
            it.Finished = DateTime.Now;
            log.Warn(">> 批量取消：" + it.DisplayName);
        }

        private void OnBatchDelete(object sender, EventArgs e)
        {
            if (store == null || jobList == null) return;
            List<string> ids = jobList.CheckedIds;
            List<JobItem> picked = new List<JobItem>();
            for (int i = 0; i < ids.Count; i++)
            {
                JobItem it = store.ById(ids[i]);
                if (it == null) continue;
                if (it.IsRunning)
                {
                    SetStatus("正在下载的任务不能删除，请先取消勾选", Theme.Orange);
                    continue;
                }
                picked.Add(it);
            }
            if (picked.Count == 0)
            {
                SetStatus("请先勾选要删除的任务", Theme.Orange);
                return;
            }
            AskDelete(picked, true);
        }

        /// <summary>二次确认：把要删的文件列清楚，默认焦点在「取消」上，防手滑</summary>
        private void AskDelete(List<JobItem> picked, bool batch)
        {
            if (picked == null || picked.Count == 0) return;

            StringBuilder sb = new StringBuilder();
            sb.Append("将从磁盘永久删除以下 ");
            sb.Append(picked.Count);
            sb.AppendLine(" 个任务的文件（不进回收站）：");
            sb.AppendLine();
            int show = Math.Min(picked.Count, 8);
            for (int i = 0; i < show; i++)
            {
                JobItem it = picked[i];
                string p = it.Path;
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) p = FindProduct(it);
                sb.Append("  ");
                sb.Append(i + 1);
                sb.Append(". ");
                sb.Append(it.DisplayName);
                if (string.IsNullOrEmpty(p)) sb.Append("（记录，磁盘上已无文件）");
                else sb.Append("（" + Path.GetFileName(p) + "）");
                sb.AppendLine();
            }
            if (picked.Count > show) sb.AppendLine("  …等共 " + picked.Count + " 个");
            sb.AppendLine();
            sb.Append("删除后无法恢复，同时会从队列里移除这些记录。确定删除？");

            DialogResult r = MessageBox.Show(this, sb.ToString(),
                batch ? "批量删除确认" : "删除确认",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (r != DialogResult.OK) return;

            DeleteJobs(picked, batch);
        }

        private void DeleteJobs(List<JobItem> picked, bool batch)
        {
            int files = 0;
            int missing = 0;
            int failed = 0;
            int skipped = 0;

            for (int i = 0; i < picked.Count; i++)
            {
                JobItem it = picked[i];
                // P1-10：正被槽位占着的条目不删——删掉 JobItem 之后槽位收尾时回查不到它，
                // 引擎进程还在写盘、任务记录却已消失，只能落成一个删不干净的孤儿。
                // 想让它在跑的时候消失，先暂停/取消，等收尾再删。
                if (ItemBusy(it))
                {
                    skipped++;
                    log.Warn(">> 任务正在下载，已跳过删除：" + it.DisplayName + "（先暂停或取消，收尾后再删）");
                    continue;
                }
                string p = it.Path;
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) p = FindProduct(it);
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                {
                    try
                    {
                        File.Delete(p);
                        files++;
                        log.Warn(">> 已删除文件：" + p);
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        log.Err(">> 删除文件失败：" + p + " —— " + ex.Message);
                    }
                }
                else
                {
                    missing++;
                }

                // 续传文件顺手清掉，否则点「继续」会把刚删的任务又拉回来
                string res = ResumePathOf(it);
                if (res.Length > 0) Fs.TryDeleteFile(res);

                if (currentItem == it) currentItem = null;
                store.Items.Remove(it);
            }

            MarkJobsDirtyUrgent();
            RefreshQueue();
            UpdateBatchBar();

            StringBuilder msg = new StringBuilder();
            msg.Append("已删除 " + files + " 个文件");
            if (missing > 0) msg.Append("，" + missing + " 条记录没有对应文件");
            if (failed > 0) msg.Append("，" + failed + " 个删除失败（见日志）");
            if (skipped > 0) msg.Append("，" + skipped + " 条正在下载已跳过");
            log.Ok(">> " + msg.ToString());
            SetStatus(msg.ToString(), failed > 0 ? Theme.Orange : Theme.Green);

            if (batch) ExitBatchMode();
        }

        // ========================= 开始 / 暂停钩子 =========================
        /// <summary>用户点「开始」时把队列从暂停态放出来（OnStart 调用）</summary>
        private void ResetQueueHold()
        {
            queueHold = false;
        }

        // ========================= 自绘小控件 =========================
        /// <summary>顶部小垃圾桶：点一下进批量删除，已勾选时显示数量角标</summary>
        private sealed class TrashButton : Control
        {
            private bool hover;
            private bool active;
            private int badge;

            public TrashButton()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                       | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                BackColor = Theme.Card;
                Cursor = Cursors.Hand;
                TabStop = false;
            }

            public bool Active
            {
                get { return active; }
                set { active = value; Invalidate(); }
            }

            public int Badge
            {
                get { return badge; }
                set { badge = value; Invalidate(); }
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                hover = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                hover = false;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                Color fore = active ? Theme.Red : (hover ? Theme.Text : Theme.TextDim);
                Color back = active ? Theme.FieldLock : (hover ? Theme.BtnHover : Theme.Card);
                Rectangle r = ClientRectangle;
                if (active || hover)
                {
                    using (SolidBrush b = new SolidBrush(back)) g.FillRectangle(b, r);
                    using (Pen p = new Pen(active ? Theme.Red : Theme.Border)) g.DrawRectangle(p, 0, 0, r.Width - 1, r.Height - 1);
                }

                // 桶身 + 桶盖 + 提手，四笔画完，比 emoji 字体稳
                int pad = Theme.S(4);
                int x = pad;
                int y = pad + Theme.S(2);
                int w = r.Width - pad * 2;
                int h = r.Height - pad * 2;
                using (Pen pen = new Pen(fore, Math.Max(1F, Theme.S(1))))
                {
                    g.DrawLine(pen, x + Theme.S(1), y + Theme.S(1), x + w - Theme.S(1), y + Theme.S(1));   // 盖
                    g.DrawLine(pen, x + w / 2 - Theme.S(2), y - Theme.S(1), x + w / 2 + Theme.S(2), y - Theme.S(1)); // 提手
                    g.DrawLine(pen, x + Theme.S(2), y + Theme.S(3), x + Theme.S(3), y + h);                 // 左壁
                    g.DrawLine(pen, x + w - Theme.S(2), y + Theme.S(3), x + w - Theme.S(3), y + h);         // 右壁
                    g.DrawLine(pen, x + Theme.S(3), y + h, x + w - Theme.S(3), y + h);                      // 底
                }

                if (badge > 0)
                {
                    string t = badge > 99 ? "99+" : badge.ToString();
                    using (SolidBrush b = new SolidBrush(Theme.Red))
                        g.FillEllipse(b, r.Width - Theme.S(13), 0, Theme.S(13), Theme.S(13));
                    using (Font f = Theme.Ui(7F))
                        TextRenderer.DrawText(g, t, f, new Rectangle(r.Width - Theme.S(13), 0, Theme.S(13), Theme.S(13)),
                            Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
            }
        }

        /// <summary>深色菜单渲染：ContextMenuStrip 默认是浅灰的，和这套绿底不搭</summary>
        private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer() : base(new DarkMenuColors()) { }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Dim;
                base.OnRenderItemText(e);
            }
        }

        private sealed class DarkMenuColors : ProfessionalColorTable
        {
            public override Color MenuItemSelected { get { return Theme.AccentHover; } }
            public override Color MenuItemBorder { get { return Theme.Border; } }
            public override Color MenuBorder { get { return Theme.BorderStrong; } }
            public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
            public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
            public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
            public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
            public override Color SeparatorDark { get { return Theme.Border; } }
            public override Color SeparatorLight { get { return Theme.Border; } }
        }
    }
}
