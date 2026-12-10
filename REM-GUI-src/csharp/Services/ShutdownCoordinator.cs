// =====================================================================
//  Services\ShutdownCoordinator.cs — 关窗协调（P0-3）
//  背景：早前关窗只处理了前台那一条（runner.RequestStop + Dispose），N 条并行槽
//  既不逐个发停止信号、也不把状态落成 Stopped：用户关窗再开，jobs.json 里那几条
//  仍是 Running，Normalize() 只能把它们改写成 Stopped 并留下已失效的 resume 文件；
//  更糟的是引擎进程要靠 Job 对象在进程退出时才被连带杀掉，中间那几百毫秒里
//  它们还在写 .parts 目录，下次启动续传就可能读到半截分片。
//
//  这里把「逐个发停止信号 → 有界等待退出 → 交给调用方落状态/清残留」收成一个可复用的
//  小对象：停止动作在线程池上并行执行（互不串行放大关窗耗时），等待有上限，
//  超时未退的条数交给上层写日志，绝不无限期卡住关窗。
// =====================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Rem.Core;

namespace Rem.Services
{
    public sealed class ShutdownCoordinator
    {
        /// <summary>单条任务的停止动作（内部应当只发信号 + 有界等待，不要做重活）。</summary>
        public delegate void StopAction();

        private sealed class Entry
        {
            public string Label = "";
            public StopAction Stop;
        }

        private readonly List<Entry> list = new List<Entry>();

        /// <summary>登记一条待停止的任务；label 只用于日志定位。</summary>
        public void Add(string label, StopAction stop)
        {
            if (stop == null) return;
            Entry e = new Entry();
            e.Label = label == null ? "" : label;
            e.Stop = stop;
            list.Add(e);
        }

        public int Count { get { return list.Count; } }

        /// <summary>
        /// 并行发出全部停止信号，并在 waitMs 内等待各条退出。
        /// 返回「超时仍未退出」的条数（0 表示全部按预期退出）。
        /// 任何一条抛异常都只记录不中断——关窗路径上不允许因为一条任务失败而放弃其余的停止。
        /// </summary>
        public int Run(int waitMs, Logger log)
        {
            int n = list.Count;
            if (n == 0) return 0;

            int done = 0;
            for (int i = 0; i < n; i++)
            {
                Entry e = list[i];
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    Entry cur = (Entry)state;
                    try { cur.Stop(); }
                    catch (Exception ex)
                    {
                        if (log != null) log.Err(">> 关窗时停止任务失败（" + cur.Label + "）：" + ex.Message);
                    }
                    finally { Interlocked.Increment(ref done); }
                }, e);
            }

            int limit = waitMs < 0 ? 0 : waitMs;
            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                if (Thread.VolatileRead(ref done) >= n) break;
                if (sw.ElapsedMilliseconds >= limit) break;
                Thread.Sleep(40);
            }
            sw.Stop();

            int pending = n - Thread.VolatileRead(ref done);
            if (log != null)
            {
                if (pending > 0)
                    log.Warn(">> 关窗时仍有 " + pending + "/" + n + " 个任务未在 " + limit
                        + "ms 内退出，已交回系统连带结束（进程退出时会带走引擎）");
                else
                    log.Dim(">> 关窗停止了 " + n + " 个任务，耗时约 " + sw.ElapsedMilliseconds + "ms");
            }
            return pending;
        }
    }
}
