// =====================================================================
//  UI\MainForm.Job.Consume.cs — 引擎输出的独立消费线程（P1-3 / P1-1）
//
//  早前每 100ms 的一拍里把 runner 队列整个 Drain 出来、整批喂给 HandleLines，
//  引擎刷进度时会一拍涌进上万行，界面就僵住一拍甚至几拍（表现为拖动/点击全掉帧）。
//  现在：独立消费线程把行搬进有界积压，UI 每拍只渲染固定的一片，
//  还有余量就回投一次 BeginInvoke 继续，任何一拍的工作量都是有上界的。
// =====================================================================
using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

using Rem.Core;
using Rem.Engine;

namespace Rem.UI
{
    public sealed partial class MainForm : Form
    {
        // 每次渲染最多处理的引擎输出行数（一拍之内的工作量上界）
        private const int JobLinesPerFlush = 400;
        // 积压上限：消费线程比 UI 渲染快时兜底，超了丢最旧的普通行，错误行与最新行永远保留
        private const int JobBacklogMax = 20000;

        private readonly object jobGate = new object();
        private readonly List<LineItem> jobBacklog = new List<LineItem>();
        private Thread thDrain;
        private volatile bool drainStop = false;
        private JobRunner drainRunner;
        private bool jobFlushPosted = false;
        private long jobLinesDropped = 0;

        /// <summary>盯住本次任务的输出。每次起跑都换新线程，旧的一律先停。</summary>
        private void StartDrain(JobRunner r)
        {
            StopDrain(300);
            if (r == null) return;
            lock (jobGate)
            {
                jobBacklog.Clear();
                jobFlushPosted = false;
            }
            drainRunner = r;
            drainStop = false;
            Thread t = new Thread(DrainLoop);
            t.IsBackground = true;
            t.Name = "re-drain";
            thDrain = t;
            t.Start();
        }

        /// <summary>停掉消费线程：只 Join 极短时间，绝不把 UI 线程拖在这里。</summary>
        private void StopDrain(int ms)
        {
            drainStop = true;
            Thread t = thDrain;
            thDrain = null;
            if (t == null) return;
            bool exited = false;
            try
            {
                if (t == Thread.CurrentThread) return;
                exited = t.Join(ms);
                if (!exited)
                {
                    // Join 超时不等于线程已停：它可能正卡在 DrainBatch 或一次渲染回调里。
                    // 丢掉引用就等于放任一条看不见的野线程，它会和调用方的残行补取抢同一份队列，
                    // 顺序也保不住。再给一小段窗口，仍不退就把引用挂回去，等下一轮收尾接着 join。
                    exited = t.Join(200);
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            if (!exited)
            {
                if (thDrain == null) thDrain = t;
                if (log != null) log.Diag("输出消费线程未在等待窗口内退出，已留待下一轮收尾继续 join", "Drain.Stop");
            }
        }

        private void DrainLoop()
        {
            int idle = 0;
            while (!drainStop)
            {
                JobRunner r = drainRunner;
                if (r == null) return;
                List<LineItem> batch = null;
                try { batch = r.DrainBatch(512); }
                catch (Exception ex)
                {
                    Note.Swallow("MainForm.DrainLoop", ex);
                    if (log != null) log.Diag("取引擎输出异常：" + ex.Message, "MainForm.Drain");
                }
                if (batch == null || batch.Count == 0)
                {
                    // 进程已退且队列见底：再确认两轮没有余量就收工，收尾由 CompleteJob 负责
                    if (r.HasExited) { idle++; if (idle >= 3) return; }
                    else idle = 0;
                    try { Thread.Sleep(20); }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                    continue;
                }
                idle = 0;
                AppendJobLines(batch);
                PostJobFlush();
            }
        }

        /// <summary>把一批行并进积压（任何线程可调，纯内存操作，不碰界面）。</summary>
        private void AppendJobLines(List<LineItem> lines)
        {
            if (lines == null || lines.Count == 0) return;
            lock (jobGate)
            {
                jobBacklog.AddRange(lines);
                if (jobBacklog.Count <= JobBacklogMax) return;
                int over = jobBacklog.Count - JobBacklogMax;
                int idx = 0;
                while (over > 0 && idx < jobBacklog.Count)
                {
                    LineItem li = jobBacklog[idx];
                    // 只丢最旧的普通行：错误行是排障依据，丢谁都不能丢它
                    if (li != null && li.IsErr) { idx++; continue; }
                    jobBacklog.RemoveAt(idx);
                    over--;
                    jobLinesDropped++;
                }
            }
        }

        /// <summary>请求一次异步渲染：同一时刻只挂一个 BeginInvoke，免得消息队列被塞满。</summary>
        private void PostJobFlush()
        {
            lock (jobGate)
            {
                if (jobFlushPosted) return;
                jobFlushPosted = true;
            }
            try { BeginInvoke((Action)FlushJobLines); }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.PostJobFlush", ex);
                lock (jobGate) { jobFlushPosted = false; }
            }
        }

        /// <summary>UI 线程：渲染有界的一片积压行；还有余量就回投下一拍，绝不在这一拍里清空。</summary>
        private void FlushJobLines()
        {
            lock (jobGate) { jobFlushPosted = false; }
            List<LineItem> take = null;
            bool more = false;
            lock (jobGate)
            {
                if (jobBacklog.Count > 0)
                {
                    int n = jobBacklog.Count;
                    if (n > JobLinesPerFlush) n = JobLinesPerFlush;
                    take = jobBacklog.GetRange(0, n);
                    jobBacklog.RemoveRange(0, n);
                    more = jobBacklog.Count > 0;
                }
            }
            if (take != null)
            {
                try { HandleLines(take); }
                catch (Exception ex)
                {
                    Note.Swallow("MainForm.FlushJobLines", ex);
                    if (log != null) log.Err(">> 日志行处理失败：" + ex.Message);
                }
            }
            if (more) PostJobFlush();
        }

        /// <summary>
        /// UI 线程：把积压一次性渲染完（只给收尾路径用）。
        /// CompleteJob 的失败判定依赖 HandleLines 里的 sawJobFailed / 产物校验，必须先冲到见底再判定。
        /// </summary>
        private void FlushJobLinesAll()
        {
            for (int guard = 0; guard < 200; guard++)
            {
                List<LineItem> take = null;
                lock (jobGate)
                {
                    if (jobBacklog.Count == 0) break;
                    take = new List<LineItem>(jobBacklog);
                    jobBacklog.Clear();
                }
                if (take == null) break;
                try { HandleLines(take); }
                catch (Exception ex)
                {
                    Note.Swallow("MainForm.FlushJobLinesAll", ex);
                    if (log != null) log.Err(">> 日志行处理失败：" + ex.Message);
                }
            }
            // 跑满轮次上限仍有积压：这些行既不能留在队列里无人处理，也不能静默丢掉。
            // 计入丢行统计并留痕，收尾那行「共丢弃 N 行」才对得上号。
            int flushLeft = 0;
            lock (jobGate)
            {
                flushLeft = jobBacklog.Count;
                if (flushLeft > 0) jobBacklog.Clear();
            }
            if (flushLeft > 0)
            {
                jobLinesDropped += flushLeft;
                if (log != null) log.Warn(">> 收尾刷新到达轮次上限，仍有 " + flushLeft + " 行日志未渲染（完整内容见日志文件）");
            }
            // 积压里被丢过行，必须在日志里留痕，不能让用户以为 estimator/判定是完整的
            long dropped = Interlocked.Exchange(ref jobLinesDropped, 0);
            if (dropped > 0) ObsDropped(obsFgId, dropped);   // P3-5：UI 侧丢行入账
            if (dropped > 0 && log != null)
                log.Diag("引擎输出积压超过 " + JobBacklogMax + " 行，已丢弃最旧 " + dropped + " 行（错误行保留）", "MainForm.Consume");
        }
    }
}
