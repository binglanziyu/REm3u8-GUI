// =====================================================================
//  UI\MainForm.Job.Tick.cs — MainForm 的定时轮询分区（partial 拆分）
//  纯代码搬移，逻辑与行为与拆分前完全一致（重构方案第 2 章）
// =====================================================================
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Rem.Core;
using Rem.Engine;
using Rem.Interop;
using Rem.Services;

namespace Rem.UI
{
    public sealed partial class MainForm : Form
    {
        private void OnTick(object sender, EventArgs e)
        {
            ticks++;

            // 每个子步骤独立兜底（P17）：单点异常不再连带跳过本 tick 的其余逻辑，
            // 也不会让一次 UI 更新失误演进成“进度卡死但无日志”。
            Step("drain", delegate () { FlushLog(); });
            Step("banner", delegate ()
            {
                // 横幅到点自动收，别一直压着日志；收起后日志原样露出来
                if (banner != null && banner.Visible && bannerUntil != DateTime.MinValue
                    && DateTime.Now >= bannerUntil) HideBanner();
            });
            Step("job", delegate ()
            {
                if (runner != null)
                {
                    // P1-3：排空已由独立消费线程（re-drain）完成，这一拍只渲染有界的一片，
                    // 早前在这里一次 Drain 整个队列喂给 HandleLines，输出猛时界面直接卡死
                    FlushJobLines();
                    if (runner.HasExited) CompleteJob();
                }
            });
            // 引擎分片计数不动、但分片确实在落盘时，用临时目录里的文件数反推进度（500ms 一采）
            Step("parts", delegate () { if (ticks % 5 == 0) SamplePartsProgress(); });
            // 队列心跳：同步当前项进度、空闲时推进下一条、给列表里的跳动百分比喂相位
            Step("queue", delegate () { OnQueueTick(); });
            Step("precheck", delegate ()
            {
                if (state == RunState.Precheck && !preBusy && preDone) ConsumePrecheck();
            });
            // 续传探活看门狗（P1-8）：回调没回来就 15s 后强制复位，别把 resumeProbing 卡成死锁
            Step("resumeProbe", delegate () { CheckResumeProbeTimeout(); });
            Step("update", delegate ()
            {
                if (!updBusy && updDone)
                {
                    updDone = false;
                    ConsumeUpdate();
                }
            });
            Step("engine", delegate ()
            {
                if (engineProbeDone)
                {
                    engineProbeDone = false;
                    ApplyEngineVersions();
                }
            });
            Step("tools", delegate ()
            {
                if (toolsReady)
                {
                    toolsReady = false;
                    RefreshEngineList();
                    StartEngineProbe();
                }
            });
            Step("installPct", delegate ()
            {
                if (installBusy && installPct >= 0)
                {
                    lblUpd.Text = "下载中 " + installPct + "%";
                    lblUpd.ForeColor = Theme.Blue;
                }
            });
            Step("install", delegate ()
            {
                if (installDone)
                {
                    installDone = false;
                    ConsumeInstall();
                }
            });
            Step("deferred", delegate ()
            {
                if (deferredUpdate && ticks >= 10)
                {
                    deferredUpdate = false;
                    StartUpdateCheck(true);
                }
            });
            // 第二个实例或系统拖放传来的链接：每 1 秒探一次中转文件
            Step("drop", delegate ()
            {
                if (ticks % 10 == 0) DrainStartupDrop();
            });
            // 会话日志每秒落盘一次，避免异常退出丢最后几行
            Step("flush", delegate () { if (ticks % 10 == 0) log.FlushFile(); });
            Step("status", delegate ()
            {
                // 落盘整体失效时常驻提示，别让用户以为日志文件里还能查到本次会话（D18）
                if (log.DiskBroken)
                {
                    SetStatus("日志未落盘：写文件失败，界面日志仍可用", Theme.Orange);
                    return;
                }
                if (state == RunState.Running && jobPhase == JobPhase.Post)
                {
                    // 不确定态要动起来才有「在干活」的观感：每拍推进一次脉冲相位并重绘
                    indetPhase++;
                    // 相位只在极端长跑时才回绕：阈值太低（原来 1000 拍≈8 分钟）会让色块在
                    // 合并阶段中途跳回起点，看着像从头又跑一遍
                    if (indetPhase > 100000) indetPhase = 0;
                }
                if (state == RunState.Running && ticks % 5 == 0)
                {
                    TimeSpan el = DateTime.Now - jobStart;
                    if (el.TotalSeconds >= 1)
                    {
                        // 阶段要说出来：合并/混流时还写「下载中」，用户会以为下载卡住了
                        string phase = jobPhase == JobPhase.Post ? "合并/混流中 " : "下载中 ";
                        SetStatus(phase + currentName() + "   " + FormatDuration(el), Theme.Accent);
                    }
                }
            });
        }

        /// <summary>执行一个 tick 子步骤：异常就地兜底 + 落诊断，不牵连其他步骤。</summary>
        private void Step(string tag, Action run)
        {
            try
            {
                run();
            }
            catch (Exception ex)
            {
                Note.Swallow("Tick:" + tag, ex);
                log.Diag("Tick 步骤失败 " + tag + "：" + ex.Message + "\r\n" + ex.StackTrace, "Tick");
            }
        }

        private string currentName()
        {
            return currentArgs == null ? "" : currentArgs.SaveName;
        }

        private static string FormatDuration(TimeSpan t)
        {
            if (t.TotalHours >= 1) return ((int)t.TotalHours) + ":" + t.ToString("mm\\:ss");
            return t.ToString("mm\\:ss");
        }

        // ------------------------------------------------------------
        //  P2-7：分片计数的增量缓存
        //  原实现每 5 拍（≈500ms）对整个临时目录做一次全递归 EnumerateFiles + 逐个 FileInfo，
        //  分片上万的流相当于每秒扫两万个文件，机械盘 / 杀软环境下整帧 IO 抖动，界面跟着卡顿。
        //  现在收两层：
        //    1) 时间节流：同一目录 1.5 秒内最多统计一次，节流窗口内直接用上次结果；
        //    2) 增量统计：目录树仍走一遍（目录数比文件数小一个量级），
        //       但只对「目录 mtime 变了」的目录重新浅扫文件，其余直接复用上次计数。
        // ------------------------------------------------------------
        private sealed class SegDirStat
        {
            public int Count;
            public DateTime Stamp;
        }

        private readonly Dictionary<string, SegDirStat> segDirCache = new Dictionary<string, SegDirStat>();
        private string segCacheDir = "";
        private DateTime segCacheAt = DateTime.MinValue;
        private int segLastTotal = 0;
        private const double SegMinIntervalSeconds = 1.5;

        /// <summary>
        /// 续传起跑垫底：把「盘上已有的分片数」先写进进度，让续传开局就显示真实位置，
        /// 并把这一格记成进度下限（Progress.DoneFloor）——引擎续传时从 0 重新报数也不会往前倒。
        /// </summary>
        private void SeedResumeProgress(Progress p, string dir)
        {
            if (p == null) return;
            int n = CountSegmentsIncremental(dir);
            if (n <= 0) return;
            // 顺手把这次统计结果塞进采样缓存：下一拍 SamplePartsProgress 不必重复扫盘
            segCacheDir = dir;
            segCacheAt = DateTime.Now;
            segLastTotal = n;
            if (p.SeedDone(n))
            {
                log.Dim(">> 续传起点：盘上已有 " + n + " 个分片，进度自 " + p.PercentInt + "% 起算");
            }
        }

        /// <summary>
        /// 兜底进度：某些流（实测 fMP4 + AES-128）引擎的进度帧全程停在 0/N，
        /// 只有临时目录里落盘的分片数是真的。只在「引擎超过 2 秒没报过新帧」时接管，
        /// 正常流永远走不到这里，不会和引擎自己的计数打架。
        /// </summary>
        private void SamplePartsProgress()
        {
            if (state != RunState.Running) return;
            if (jobPhase != JobPhase.Download) return;
            if (prog.Total <= 0) return;
            if ((DateTime.Now - prog.LastFrameAt).TotalSeconds < 2) return;
            string dir = currentArgs == null ? "" : currentArgs.TmpDir;
            int n;
            if (string.Equals(dir, segCacheDir, StringComparison.Ordinal)
                && (DateTime.Now - segCacheAt).TotalSeconds < SegMinIntervalSeconds)
            {
                // 节流窗口内不碰磁盘：用上一次的结果，界面不会因为少采一两次而失真
                n = segLastTotal;
            }
            else
            {
                n = CountSegmentsIncremental(dir);
                segCacheDir = dir;
                segCacheAt = DateTime.Now;
                segLastTotal = n;
            }
            if (n <= 0) return;
            if (prog.SyncDone(n)) RefreshProgressUi();
        }

        /// <summary>
        /// 增量统计临时目录里已落盘的分片：只认媒体分片扩展名。
        /// .json/.m3u8/.txt 这些元数据不算，否则总数 64 的流会被数成几百，进度条直接冲出 100%。
        /// </summary>
        private int CountSegmentsIncremental(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                if (segDirCache.Count > 0) segDirCache.Clear();
                return 0;
            }
            List<string> dirs = new List<string>();
            dirs.Add(dir);
            try
            {
                // 目录树必须走一遍：引擎把分片放在临时目录下的同名深目录里
                // （实测 ...\.parts\<n>\<n>\0____\00.ts），只数顶层永远得到 0，兜底进度会彻底失效
                dirs.AddRange(Directory.GetDirectories(dir, "*", SearchOption.AllDirectories));
            }
            catch (Exception __ex) { Note.Swallow("Tick.SegDirs", __ex); }

            int total = 0;
            for (int i = 0; i < dirs.Count; i++)
            {
                string d = dirs[i];
                DateTime stamp;
                try { stamp = Directory.GetLastWriteTimeUtc(d); }
                catch (Exception __ex) { Note.Swallow("Tick.SegStamp", __ex); stamp = DateTime.MinValue; }
                SegDirStat st;
                if (segDirCache.TryGetValue(d, out st) && st.Stamp == stamp)
                {
                    // 目录没动静（没有新增/删除文件）→ 直接复用上次计数，不重扫
                    total += st.Count;
                    continue;
                }
                int c = CountMediaFilesShallow(d);
                if (st == null)
                {
                    st = new SegDirStat();
                    segDirCache[d] = st;
                }
                st.Count = c;
                st.Stamp = stamp;
                total += c;
            }
            // 目录数少于缓存条目（任务收尾删了临时目录）：整体清缓存，下一拍重扫一次，避免脏缓存越积越多
            if (segDirCache.Count > dirs.Count) segDirCache.Clear();
            return total;
        }

        /// <summary>只数本层目录里的媒体分片（不递归；递归由上层按目录逐个调度）。</summary>
        private static int CountMediaFilesShallow(string dir)
        {
            int n = 0;
            try
            {
                // 流式枚举：分片上万的流用 GetFiles 会一次分配上万个字符串，全是 GC 压力
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    string ext = Path.GetExtension(file);
                    if (ext.Length == 0) continue;
                    ext = ext.ToLowerInvariant();
                    if (ext != ".ts" && ext != ".m4s" && ext != ".m4a" && ext != ".m4v"
                        && ext != ".aac" && ext != ".mp4" && ext != ".mp3") continue;
                    // 预分配的空壳文件不计入：只有真的收到数据才算下一个分片
                    try { if (new FileInfo(file).Length > 0) n++; }
                    catch (Exception __ex) { Note.Swallow("Tick.SegSize", __ex); }
                }
            }
            catch (Exception __ex) { Note.Swallow("Tick.SegFiles", __ex); }
            return n;
        }
    }
}
