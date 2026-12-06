// =====================================================================
//  UI\JobList.cs — 左侧任务队列列表（自绘，零子控件）
//  每行：序号 | 任务名（按可用宽度省略） | 右侧完成进度（运行中脉动跳动）
//  批量模式：序号变成勾选框；双击打开、右键菜单、滚轮滚动。
// =====================================================================
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Rem.Services;

namespace Rem.UI
{
    public sealed class JobList : Control
    {
        /// <summary>双击某行（参数：任务 Id）</summary>
        public event Action<string> ItemActivated;
        /// <summary>右键某行（参数：任务 Id、屏幕坐标）</summary>
        public event Action<string, Point> ItemMenu;
        /// <summary>按 Delete 键请求删除（参数：任务 Id）</summary>
        public event Action<string> DeleteRequested;
        /// <summary>选中项变化</summary>
        public event EventHandler SelectionChanged;
        /// <summary>批量模式下勾选数量变化</summary>
        public event EventHandler CheckedChanged;

        private List<JobItem> items = new List<JobItem>();
        private readonly HashSet<string> checkedIds = new HashSet<string>();
        private int scroll;
        private int hoverIndex = -1;
        private string selectedId = "";
        private int phase;
        private readonly int rowH;
        private bool batchMode;
        private bool draggingBar;
        private int dragOffset;

        public JobList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.OptimizedDoubleBuffer
                   | ControlStyles.UserPaint
                   | ControlStyles.ResizeRedraw
                   | ControlStyles.Selectable, true);
            BackColor = Theme.Card;
            ForeColor = Theme.Text;
            Font = Theme.Ui(9F);
            TabStop = true;
            rowH = Theme.S(34);
        }

        public int RowHeight { get { return rowH; } }

        public List<JobItem> Items
        {
            get { return items; }
            set
            {
                items = value == null ? new List<JobItem>() : value;
                DropStaleChecks();
                ClampScroll();
                Invalidate();
            }
        }

        public string SelectedId
        {
            get { return selectedId; }
            set
            {
                if (selectedId == value) return;
                selectedId = value == null ? "" : value;
                Invalidate();
                if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
            }
        }

        public bool BatchMode
        {
            get { return batchMode; }
            set
            {
                if (batchMode == value) return;
                batchMode = value;
                if (!batchMode) checkedIds.Clear();
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        public int CheckedCount { get { return checkedIds.Count; } }

        public List<string> CheckedIds
        {
            get { return new List<string>(checkedIds); }
        }

        public bool IsChecked(string id)
        {
            return !string.IsNullOrEmpty(id) && checkedIds.Contains(id);
        }

        public void ClearChecks()
        {
            if (checkedIds.Count == 0) return;
            checkedIds.Clear();
            Invalidate();
            if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
        }

        /// <summary>心跳：推进百分比脉动动画（只有存在运行中任务时才重绘，省电）</summary>
        public void SetPhase(int p)
        {
            phase = p;
            if (HasRunning()) Invalidate();
        }

        /// <summary>让某条任务滚动到可视区（自动跟踪正在下载的那一条）</summary>
        public void EnsureVisible(string id)
        {
            if (string.IsNullOrEmpty(id) || rowH <= 0) return;
            int idx = IndexOf(id);
            if (idx < 0) return;
            int top = idx * rowH;
            int bottom = top + rowH;
            int viewH = ClientSize.Height;
            if (top < scroll) SetScroll(top);
            else if (bottom > scroll + viewH) SetScroll(bottom - viewH);
        }

        private bool HasRunning()
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] != null && items[i].IsRunning) return true;
            }
            return false;
        }

        private int IndexOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return -1;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] != null && items[i].Id == id) return i;
            }
            return -1;
        }

        private JobItem ItemAt(int index)
        {
            if (index < 0 || index >= items.Count) return null;
            return items[index];
        }

        private void DropStaleChecks()
        {
            if (checkedIds.Count == 0) return;
            List<string> drop = new List<string>();
            foreach (string id in checkedIds)
            {
                if (IndexOf(id) < 0) drop.Add(id);
            }
            for (int i = 0; i < drop.Count; i++) checkedIds.Remove(drop[i]);
        }

        // ======================= 布局计算 =======================
        private int PadLeft { get { return Theme.S(6); } }
        private int Gap { get { return Theme.S(6); } }
        private int BarW { get { return Theme.S(3); } }

        private int NumWidth { get { return Theme.S(batchMode ? 26 : 22); } }

        /// <summary>右侧进度列宽：要放得下「100%」「合并中」这类最宽文案</summary>
        private int RightWidth { get { return Theme.S(48); } }

        private int TextLeft { get { return PadLeft + NumWidth + Gap; } }

        private int TextWidth
        {
            get
            {
                int w = ClientSize.Width - TextLeft - RightWidth - Theme.S(8) - BarW;
                return w < Theme.S(16) ? Theme.S(16) : w;
            }
        }

        private int ViewHeight { get { return ClientSize.Height; } }

        private int ContentHeight { get { return items.Count * rowH; } }

        private int MaxScroll
        {
            get
            {
                int m = ContentHeight - ViewHeight;
                return m > 0 ? m : 0;
            }
        }

        private void ClampScroll()
        {
            int m = MaxScroll;
            if (scroll > m) scroll = m;
            if (scroll < 0) scroll = 0;
        }

        private void SetScroll(int v)
        {
            int m = MaxScroll;
            if (v > m) v = m;
            if (v < 0) v = 0;
            if (v == scroll) return;
            scroll = v;
            Invalidate();
        }

        private int HitIndex(Point p)
        {
            if (rowH <= 0) return -1;
            int y = p.Y + scroll;
            if (y < 0) return -1;
            int idx = y / rowH;
            if (idx < 0 || idx >= items.Count) return -1;
            return idx;
        }

        // ======================= 绘制 =======================
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            using (SolidBrush b = new SolidBrush(Theme.Card)) g.FillRectangle(b, ClientRectangle);

            if (items.Count == 0)
            {
                TextRenderer.DrawText(g, "暂无任务", Font,
                    new Rectangle(PadLeft, 0, ClientSize.Width - PadLeft * 2, ClientSize.Height),
                    Theme.Dim,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                return;
            }

            int first = scroll / rowH;
            int y0 = -(scroll % rowH);
            for (int i = first; i < items.Count; i++)
            {
                int y = y0 + (i - first) * rowH;
                if (y > ViewHeight) break;
                JobItem it = items[i];
                if (it == null) continue;
                DrawRow(g, it, i, y, i == hoverIndex, it.Id == selectedId);
            }

            if (MaxScroll > 0) DrawScrollBar(g);
        }

        private void DrawRow(Graphics g, JobItem it, int index, int y, bool hover, bool selected)
        {
            Rectangle row = new Rectangle(0, y, ClientSize.Width, rowH);

            if (it.IsRunning)
            {
                using (SolidBrush b = new SolidBrush(Theme.CardHover)) g.FillRectangle(b, row);
            }
            else if (selected)
            {
                using (SolidBrush b = new SolidBrush(Theme.Field)) g.FillRectangle(b, row);
            }
            else if (hover)
            {
                using (SolidBrush b = new SolidBrush(Theme.CardHover)) g.FillRectangle(b, row);
            }

            // 运行中的左色条：一眼看出正在下哪一条
            if (it.IsRunning)
            {
                using (SolidBrush b = new SolidBrush(Theme.AccentLight))
                    g.FillRectangle(b, new Rectangle(0, y + Theme.S(3), Theme.S(2), rowH - Theme.S(6)));
            }

            // 行底分割线
            using (Pen p = new Pen(Theme.Border))
            {
                g.DrawLine(p, Theme.S(4), y + rowH - 1, ClientSize.Width - Theme.S(4), y + rowH - 1);
            }

            bool ticked = batchMode && checkedIds.Contains(it.Id);
            int numY = y + rowH / 2;

            if (batchMode)
            {
                int box = Theme.S(12);
                int bx = PadLeft + (NumWidth - box) / 2;
                int by = numY - box / 2;
                Rectangle r = new Rectangle(bx, by, box, box);
                if (ticked)
                {
                    using (SolidBrush b = new SolidBrush(Theme.AccentHover)) g.FillRectangle(b, r);
                    using (Pen p = new Pen(Theme.AccentLight)) g.DrawRectangle(p, r);
                    using (Pen c = new Pen(Theme.Text, Math.Max(1F, Theme.S(1))))
                    {
                        g.DrawLine(c, bx + Theme.S(3), by + box / 2, bx + box / 2, by + box - Theme.S(3));
                        g.DrawLine(c, bx + box / 2, by + box - Theme.S(3), bx + box - Theme.S(3), by + Theme.S(3));
                    }
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(Theme.Field)) g.FillRectangle(b, r);
                    using (Pen p = new Pen(Theme.BorderStrong)) g.DrawRectangle(p, r);
                }
            }
            else
            {
                // 序号：右对齐，运行中的变成 "▶" 前面那一条不影响阅读
                string no = (index + 1).ToString();
                TextRenderer.DrawText(g, no, Font,
                    new Rectangle(PadLeft, y, NumWidth, rowH),
                    it.IsRunning ? Theme.AccentLight : Theme.Dim,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            // 任务名：宽度不够就省略号，拖窄左栏时按字截断
            Color nameColor = it.IsRunning ? Theme.Text : (it.IsDone ? Theme.TextDim : Theme.Text);
            TextRenderer.DrawText(g, it.DisplayName, Font,
                new Rectangle(TextLeft, y, TextWidth, rowH), nameColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            DrawProgress(g, it, y);
        }

        /// <summary>右侧进度：运行中百分比按进度跳动并做亮度脉动，其他状态给结论文字</summary>
        private void DrawProgress(Graphics g, JobItem it, int y)
        {
            Rectangle area = new Rectangle(ClientSize.Width - RightWidth - Theme.S(6), y, RightWidth, rowH);
            string text;
            Color color;

            if (it.IsRunning)
            {
                text = it.Post && it.Pct >= 100 ? "混流中" : Math.Max(0, Math.Min(100, it.Pct)).ToString() + "%";
                double s = Math.Sin(it.Phase * 0.42);
                color = Blend(Theme.AccentLight, Theme.Green, (float)((s + 1.0) / 2.0));
                // 轻微上下浮动，让数字"活着"，不是一块死板的静态百分比
                int dy = (int)Math.Round(Math.Sin(it.Phase * 0.55) * Theme.S(1));
                TextRenderer.DrawText(g, text, Font, new Rectangle(area.X, area.Y + dy, area.Width, area.Height),
                    color, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                return;
            }

            if (it.IsQueued)
            {
                text = "等待";
                color = Theme.Dim;
            }
            else if (it.IsDone)
            {
                text = "100%";
                color = Theme.Green;
            }
            else if (it.IsStopped)
            {
                text = "暂停";
                color = Theme.Orange;
            }
            else
            {
                text = "失败";
                color = Theme.Red;
            }

            TextRenderer.DrawText(g, text, Font, area, color,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private void DrawScrollBar(Graphics g)
        {
            int x = ClientSize.Width - BarW;
            int h = ViewHeight;
            using (SolidBrush b = new SolidBrush(Theme.Field)) g.FillRectangle(b, new Rectangle(x, 0, BarW, h));
            int content = ContentHeight;
            int barH = Math.Max(Theme.S(18), h * h / Math.Max(content, 1));
            int maxScroll = MaxScroll;
            int barY = maxScroll <= 0 ? 0 : (h - barH) * scroll / maxScroll;
            using (SolidBrush b = new SolidBrush(Theme.BorderStrong)) g.FillRectangle(b, new Rectangle(x, barY, BarW, barH));
        }

        private static Color Blend(Color a, Color b, float t)
        {
            if (t < 0F) t = 0F;
            if (t > 1F) t = 1F;
            int r = (int)Math.Round(a.R + (b.R - a.R) * t);
            int g2 = (int)Math.Round(a.G + (b.G - a.G) * t);
            int bl = (int)Math.Round(a.B + (b.B - a.B) * t);
            return Color.FromArgb(r, g2, bl);
        }

        // ======================= 交互 =======================
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Right) return;

            // 点在滚动条上：开始拖动
            if (MaxScroll > 0 && e.X >= ClientSize.Width - BarW)
            {
                draggingBar = true;
                dragOffset = e.Y;
                int h = ViewHeight;
                int barH = Math.Max(Theme.S(18), h * h / Math.Max(ContentHeight, 1));
                int barY = (int)((long)(h - barH) * scroll / Math.Max(MaxScroll, 1));
                dragOffset = e.Y - barY;
                return;
            }

            int idx = HitIndex(e.Location);
            if (idx < 0)
            {
                SelectedId = "";
                return;
            }
            JobItem it = ItemAt(idx);
            if (it == null) return;
            SelectedId = it.Id;

            if (batchMode) ToggleCheck(it.Id);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (draggingBar && MaxScroll > 0)
            {
                int h = ViewHeight;
                int barH = Math.Max(Theme.S(18), h * h / Math.Max(ContentHeight, 1));
                int span = Math.Max(1, h - barH);
                int want = (int)((long)Math.Max(0, e.Y - dragOffset) * MaxScroll / span);
                SetScroll(want);
                return;
            }
            int idx = HitIndex(e.Location);
            if (idx != hoverIndex)
            {
                hoverIndex = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            draggingBar = false;
            if (e.Button != MouseButtons.Right) return;
            int idx = HitIndex(e.Location);
            JobItem it = ItemAt(idx);
            if (it == null) return;
            SelectedId = it.Id;
            // 正在跑的任务也要能弹菜单：「暂停 / 取消」就在右键里；删文件那一项由菜单自己按状态禁用
            if (ItemMenu != null) ItemMenu(it.Id, PointToScreen(e.Location));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverIndex = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            int idx = HitIndex(e.Location);
            JobItem it = ItemAt(idx);
            if (it == null) return;
            if (batchMode) return;      // 批量模式下双击容易误触，只认勾选
            if (ItemActivated != null) ItemActivated(it.Id);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            SetScroll(scroll - (e.Delta / 120) * rowH * 2);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Space
                || keyData == Keys.Enter || keyData == Keys.Delete) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int idx = IndexOf(selectedId);

            if (e.KeyCode == Keys.Down)
            {
                if (items.Count == 0) return;
                idx = idx < 0 ? 0 : Math.Min(items.Count - 1, idx + 1);
                SelectedId = items[idx].Id;
                EnsureVisible(selectedId);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Up)
            {
                if (items.Count == 0) return;
                idx = idx < 0 ? 0 : Math.Max(0, idx - 1);
                SelectedId = items[idx].Id;
                EnsureVisible(selectedId);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Space)
            {
                if (batchMode && idx >= 0) ToggleCheck(items[idx].Id);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Enter)
            {
                if (idx >= 0 && ItemActivated != null) ItemActivated(items[idx].Id);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Delete)
            {
                if (idx >= 0 && DeleteRequested != null) DeleteRequested(items[idx].Id);
                e.Handled = true;
            }
        }

        private void ToggleCheck(string id)
        {
            System.Diagnostics.Debug.WriteLine(""); try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ui_dbg.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " toggle id=" + id + "\r\n"); } catch { }
            if (string.IsNullOrEmpty(id)) return;
            if (checkedIds.Contains(id)) checkedIds.Remove(id);
            else checkedIds.Add(id);
            Invalidate();
            if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
        }
    }
}
