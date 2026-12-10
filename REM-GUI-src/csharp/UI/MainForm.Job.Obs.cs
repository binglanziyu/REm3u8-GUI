// =====================================================================
//  UI\MainForm.Job.Obs.cs — 并发可观测性账本（报告 P3-5）
//
//  报告问题：前台 + N 条并行槽的任务生命周期只有零散的 Info/Warn 行，
//  一旦出现「任务起了没退出」「日志丢行无人知晓」「补片重启反复循环」，
//  只能靠人肉翻日志拼时间线；没有对账口径，也看不出并发度与资源占用关系。
//
//  本文件补四类可观测数据，全部写进 diag 日志（Logger.Diag，标签 JobLedger）：
//    1) 启动-退出对账表：每条任务一行开口 + 一行收口（含起止时刻、退出码）；
//       周期对账还会把「未闭合」条目单独列出来——它就是吊死的任务。
//    2) 任务级耗时账本：收口行给出实际墙钟耗时（前台用 jobStart，并行用槽位 Start）。
//    3) 丢行计数：JobRunner 丢弃行 + UI 消费积压丢弃行，按任务合并到收口行并累计。
//    4) 重启次数：自动补片重启 / 自动重试重启按任务累计，收口行一并给出。
//
//  设计约束：账本只在 UI 线程与收尾路径上读写，全程用 obsGate 短临界区保护；
//  日志走 Logger 的异步队列（P1-4），不在这里做任何磁盘 IO，也不阻塞 UI 线程。
//  C# 5 语法：不使用空条件运算符 / 字符串插值 / nameof / out var。
// =====================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace Rem.UI
{
    public sealed partial class MainForm : Form
    {
        /// <summary>一条任务的账本条目（开口 → 收口）。</summary>
        private sealed class ObsEntry
        {
            public string Id = "";
            public string Name = "";
            public string Lane = "";       // 前台 / 并行#序号
            public DateTime Start = DateTime.MinValue;
            public DateTime End = DateTime.MinValue;
            public string Result = "";     // 完成 / 完成(可疑) / 失败 / 已暂停 / 已取消
            public int ExitCode = int.MinValue;
            public int Dropped = 0;
            public int Restarts = 0;
            public bool Closed = false;

            public ObsEntry Copy()
            {
                ObsEntry c = new ObsEntry();
                c.Id = Id;
                c.Name = Name;
                c.Lane = Lane;
                c.Start = Start;
                c.End = End;
                c.Result = Result;
                c.ExitCode = ExitCode;
                c.Dropped = Dropped;
                c.Restarts = Restarts;
                c.Closed = Closed;
                return c;
            }
        }

        private const int ObsLedgerCap = 200;      // 账本上限，长跑会话不至于无限增长
        private const int ObsDumpTicks = 300;      // 心跳 100ms → 约 30 秒对一次账

        private readonly Dictionary<string, ObsEntry> obsLedger =
            new Dictionary<string, ObsEntry>(StringComparer.Ordinal);
        private readonly object obsGate = new object();
        private long obsDropTotal = 0;             // 累计丢行（引擎侧 + UI 侧）
        private int obsRestartTotal = 0;           // 累计自动重启次数
        private int obsDumpTickCount = 0;
        private string obsFgId = "";               // 前台当前任务的账本 Id（收尾时对账用）

        // ---------------------------------------------------------------
        //  开口 / 收口
        // ---------------------------------------------------------------

        /// <summary>任务起跑：登记开口时刻。同一任务（补片重启、续传重跑）再次开口时保留重启累计。</summary>
        private void ObsStart(string id, string name, string lane)
        {
            if (id == null) id = "";
            if (name == null) name = "";
            if (lane == null) lane = "";
            lock (obsGate)
            {
                ObsEntry e;
                if (obsLedger.TryGetValue(id, out e))
                {
                    e.Closed = false;
                    e.Start = DateTime.Now;
                    e.End = DateTime.MinValue;
                    e.Result = "";
                    e.ExitCode = int.MinValue;
                    e.Lane = lane;
                    e.Name = name;
                    e.Dropped = 0;
                }
                else
                {
                    e = new ObsEntry();
                    e.Id = id;
                    e.Name = name;
                    e.Lane = lane;
                    e.Start = DateTime.Now;
                    obsLedger[id] = e;
                    if (obsLedger.Count > ObsLedgerCap) ObsTrimLocked();
                }
            }
            if (log != null)
                log.Diag("任务开口 " + lane + " id=" + id + " 名称=" + name
                    + " 起 " + ObsTime(DateTime.Now), "JobLedger");
        }

        /// <summary>任务收口：写一条含耗时 / 退出码 / 丢行 / 重启的账，并做一次对账。</summary>
        private void ObsEnd(string id, string result, int code, long dropped, TimeSpan elapsed, string detail)
        {
            if (id == null) id = "";
            if (result == null) result = "";
            string line = "";
            lock (obsGate)
            {
                ObsEntry e;
                if (!obsLedger.TryGetValue(id, out e))
                {
                    // 收口找不到开口（例如解析/预检阶段就结束的任务）：补一条，别让账目对不上
                    e = new ObsEntry();
                    e.Id = id;
                    e.Lane = "未开口";
                    e.Start = DateTime.Now - elapsed;
                    obsLedger[id] = e;
                    if (obsLedger.Count > ObsLedgerCap) ObsTrimLocked();
                }
                e.End = DateTime.Now;
                e.Result = result;
                e.ExitCode = code;
                if (dropped > 0) e.Dropped = e.Dropped + (int)dropped;
                e.Closed = true;
                TimeSpan real = (e.Start != DateTime.MinValue) ? (e.End - e.Start) : elapsed;
                line = "任务收口 " + e.Lane + " id=" + e.Id + " 名称=" + e.Name
                    + " 结果=" + result
                    + " 退出码=" + (code == int.MinValue ? "NA" : code.ToString(CultureInfo.InvariantCulture))
                    + " 耗时=" + ObsSec(real)
                    + " 丢行=" + e.Dropped
                    + " 重启=" + e.Restarts
                    + ((detail == null || detail.Length == 0) ? "" : " 备注=" + detail)
                    + " 起 " + ObsTime(e.Start) + " 止 " + ObsTime(e.End);
            }
            if (log != null) log.Diag(line, "JobLedger");
            ObsDump("任务收口");
        }

        // ---------------------------------------------------------------
        //  计数：丢行 / 重启
        // ---------------------------------------------------------------

        /// <summary>丢行入账（引擎侧丢弃、UI 消费积压丢弃都走这里）。</summary>
        private void ObsDropped(string id, long n)
        {
            if (n <= 0) return;
            lock (obsGate)
            {
                obsDropTotal = obsDropTotal + n;
                if (id != null)
                {
                    ObsEntry e;
                    if (obsLedger.TryGetValue(id, out e)) e.Dropped = e.Dropped + (int)n;
                }
            }
        }

        /// <summary>自动重启入账（失败自动补片 / 产物等待后重跑等）。</summary>
        private void ObsRestart(string id, string reason)
        {
            int total;
            int mine = 0;
            lock (obsGate)
            {
                obsRestartTotal++;
                total = obsRestartTotal;
                if (id != null)
                {
                    ObsEntry e;
                    if (obsLedger.TryGetValue(id, out e))
                    {
                        e.Restarts++;
                        mine = e.Restarts;
                    }
                }
            }
            if (log != null)
                log.Diag("任务重启 id=" + (id == null ? "" : id) + " 第 " + mine + " 次（累计 " + total
                    + " 次）原因=" + (reason == null ? "" : reason), "JobLedger");
        }

        // ---------------------------------------------------------------
        //  周期对账
        // ---------------------------------------------------------------

        /// <summary>心跳里调用：约 30 秒对一次账，只在有活动任务时输出，避免空转刷日志。</summary>
        private void ObsDumpTick()
        {
            obsDumpTickCount++;
            if (obsDumpTickCount < ObsDumpTicks) return;
            obsDumpTickCount = 0;
            int active = 0;
            lock (obsGate)
            {
                foreach (KeyValuePair<string, ObsEntry> kv in obsLedger)
                {
                    if (!kv.Value.Closed) active++;
                }
            }
            if (active > 0) ObsDump("周期对账");
        }

        /// <summary>把当前账本摊平成对账表写进 diag：汇总 + 未闭合明细（吊死的任务一眼可见）。</summary>
        private void ObsDump(string trigger)
        {
            if (log == null) return;
            StringBuilder sb = new StringBuilder();
            int active = 0;
            int closed = 0;
            long dropTotal;
            int restartTotal;
            int total;
            List<ObsEntry> open = new List<ObsEntry>();
            lock (obsGate)
            {
                foreach (KeyValuePair<string, ObsEntry> kv in obsLedger)
                {
                    ObsEntry e = kv.Value;
                    if (e.Closed) closed++;
                    else { active++; open.Add(e.Copy()); }
                }
                dropTotal = obsDropTotal;
                restartTotal = obsRestartTotal;
                total = obsLedger.Count;
            }

            sb.Append("--- 并发对账（").Append(trigger == null ? "" : trigger).Append("）"
                + "账本 ").Append(total.ToString(CultureInfo.InvariantCulture))
              .Append(" 条：进行中 ").Append(active.ToString(CultureInfo.InvariantCulture))
              .Append(" / 已收口 ").Append(closed.ToString(CultureInfo.InvariantCulture))
              .Append("；累计丢行 ").Append(dropTotal.ToString(CultureInfo.InvariantCulture))
              .Append("；累计自动重启 ").Append(restartTotal.ToString(CultureInfo.InvariantCulture));
            if (open.Count == 0)
            {
                sb.Append("；无未闭合条目 ---");
            }
            else
            {
                sb.Append("；未闭合 ").Append(open.Count.ToString(CultureInfo.InvariantCulture)).Append(" 条 ---");
                for (int i = 0; i < open.Count; i++)
                {
                    ObsEntry e = open[i];
                    sb.AppendLine();
                    sb.Append("  [未闭合] ").Append(e.Lane == null ? "" : e.Lane)
                      .Append(" id=").Append(e.Id == null ? "" : e.Id)
                      .Append(" 名称=").Append(e.Name == null ? "" : e.Name)
                      .Append(" 起 ").Append(ObsTime(e.Start))
                      .Append(" 已运行 ").Append(ObsSec(DateTime.Now - e.Start))
                      .Append(" 重启 ").Append(e.Restarts.ToString(CultureInfo.InvariantCulture))
                      .Append(" 丢行 ").Append(e.Dropped.ToString(CultureInfo.InvariantCulture));
                }
            }
            log.Diag(sb.ToString(), "JobLedger");
        }

        // ---------------------------------------------------------------
        //  内部工具
        // ---------------------------------------------------------------

        /// <summary>超出上限时先清已收口的旧账（保留进行中），调用方必须已持有 obsGate。</summary>
        private void ObsTrimLocked()
        {
            List<string> dead = new List<string>();
            List<KeyValuePair<string, DateTime>> alive = new List<KeyValuePair<string, DateTime>>();
            foreach (KeyValuePair<string, ObsEntry> kv in obsLedger)
            {
                if (kv.Value.Closed) dead.Add(kv.Key);
                else alive.Add(new KeyValuePair<string, DateTime>(kv.Key, kv.Value.Start));
            }
            // 先删已收口的：从头删，直到回到上限之内（Dictionary 顺序即插入顺序，近似 FIFO）
            int over = obsLedger.Count - ObsLedgerCap;
            for (int i = 0; i < dead.Count && over > 0; i++)
            {
                obsLedger.Remove(dead[i]);
                over--;
            }
            // 极端情况（全是进行中）则不做任何删除：宁可多留几条，也不能把活动任务的对账依据删掉
        }

        private static string ObsTime(DateTime t)
        {
            if (t == DateTime.MinValue) return "NA";
            return t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        private static string ObsSec(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            if (t.TotalSeconds < 60)
                return t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
            int m = (int)(t.TotalMinutes);
            double s = t.TotalSeconds - m * 60;
            return m.ToString(CultureInfo.InvariantCulture) + "m"
                + s.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        }
    }
}
