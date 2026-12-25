// =====================================================================
//  Engine\JobRunner.cs — 子进程生命周期 + 输出行采集 + 进度帧解析
//  后台只有两个纯阻塞读取线程，不碰 UI；行数据走加锁队列，由 UI 定时器取走
// =====================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Rem.Interop;
using Rem.Services;

using Rem.Core;
namespace Rem.Engine
{
    public sealed class LineItem
    {
        public string Text = "";
        public bool IsErr = false;
        public LineItem(string text, bool isErr) { Text = text; IsErr = isErr; }
    }

    public sealed class Progress
    {
        public int Done;
        public int Total;
        // 续传底数：起跑前盘上已有的分片数（SeedDone 写入）。引擎续传时会从 0 重新报「done/总数」，
        // 没有底数就会看到进度 0% → 猛跳到 60% 多的「从 0 重头跳」；底数同时是单调下限，
        // 任何一帧小于它的 done 都被抬回底数，进度不再倒退。
        public int DoneFloor;
        public double Pct = -1;
        public string Speed = "";
        // 引擎在收口帧里给出的整片总大小（如 "1.95GB"）：这是容量，绝不能再当速率
        public string Size = "";
        // 剩余时间：直取引擎面板的 ETA 字段。自己按速率估算在变速网络上会跳得比真实值还离谱
        public string Eta = "";
        // 最近一次成功吃到进度帧的时刻，供「分片落盘兜底」判断引擎是否还在报进度
        public DateTime LastFrameAt = DateTime.MinValue;
        // 单帧分片数上限：超过这个量级的「数字/数字」几乎必然是 URL 或路径片段，不是分片计数
        private const int MaxSegments = 65535;
        // 带同帧 % 的正式面板放宽上限：上万分片的超长 HLS 确实存在
        private const int MaxSegmentsFramed = 2000000;
        // F-4：裸计数路径的护栏原来是死值 MaxSegments，超长剧集（>65535 片）在这条路上
        // 会被整帧判否（Total 永远 0），进度条只剩 0 和完成两档。改为「默认 65535、
        // 按已观测到的真实总片数自适应放宽到 MaxSegmentsFramed」：
        //   · 带 % 的正式面板 / 「N Segments」流信息行给出更大总数 → 立刻放宽；
        //   · 裸计数路径自己出现更大总数 → 要连续两帧给出同一个值才认（URL 里的
        //     时间戳、目录号每行都不同，不会连续两帧撞成同一个数）。
        private int segCeil = MaxSegments;
        // 上一帧「超出护栏」的候选总片数，用于连续两帧一致性判定
        private int segLooseProbe;
        // 当前实际生效的护栏（外部只读，供诊断/单测核对）
        public int SegCeil { get { return segCeil; } }
        // 已进入合并/混流阶段：此时引擎只刷百分比，纯 % 帧可以自由推进
        public bool PostPhase;

        // 一帧完整的引擎面板：N/M X% —— 三者必须同帧出现才认作下载进度。
        // 早先只认 N/M、也只认 %，于是 URL 里的 ".../202612061038/64649c58..." 被读成
        // 1000/64649，补片提示 "1/2" 被读成 50%（D13）
        private static readonly Regex RxFrame = new Regex(
            "(\\d+)\\s*/\\s*(\\d+)\\s+([0-9]+(?:\\.[0-9]+)?)\\s*%",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // ETA：--:--:-- 是"还没算出来"的占位；负向前瞻挡掉日志时间戳的 ".856" 毫秒尾巴
        private static readonly Regex RxEta = new Regex(
            "(\\d{1,2}:\\d{2}:\\d{2}|--:--:--)(?!\\.\\d)",
            RegexOptions.Compiled);
        private static readonly Regex RxCount = new Regex("(\\d+)\\s*/\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxPct = new Regex("([0-9]+(?:\\.[0-9]+)?)\\s*%", RegexOptions.Compiled);
        // 速率：单位后面必须真的带速率后缀（Bps / B/s / B/sec）。
        // 早先前缀后缀写成可选，于是 "2153/2153 100.00% 1.95GB - 00:00:00" 里的总量被当成 1.95 GB/s（D12）
        private static readonly Regex RxSpeed = new Regex(
            "([0-9]+(?:\\.[0-9]+)?)\\s*([KMGT])?i?B(?:ps|/s|/sec)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // 容量：同一套单位、但后面不跟速率后缀的才是总大小；负向前瞻挡住 "MBps" 这类速率
        private static readonly Regex RxSize = new Regex(
            "([0-9]+(?:\\.[0-9]+)?)\\s*([KMGT])i?B(?![A-Za-z])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // 流信息行里的分片总数：「Vid ... | 60 Segments | ~03m00s」。
        // 引擎 stdout 被重定向后，下载阶段可能一个计数帧都不给（实测本地 HLS 与 fMP4+AES-128 均为 0 帧），
        // 这行是分片总数唯一的提前来源；拿不到 Total，落盘兜底就永远停在 0/?。
        private static readonly Regex RxSegments = new Regex(
            "(\\d+)\\s*Segments\\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public void Reset()
        {
            Done = 0; Total = 0; Pct = -1; Speed = ""; Size = ""; Eta = "";
            // 底数按任务清零：否则上一条续传任务的底数会带进下一条，把新任务直接从半路开始算
            DoneFloor = 0;
            LastFrameAt = DateTime.MinValue;
            PostPhase = false;
            // F-4：护栏与探针按任务重置，避免上一条超长任务把上限带进下一条普通任务
            segCeil = MaxSegments;
            segLooseProbe = 0;
        }

        /// <summary>
        /// 抬高裸计数路径的分片护栏：只有已经由「带 % 的正式面板」或「N Segments 流信息行」
        /// 证实过更大的真实总片数，才把上限放到那个量级（硬顶 MaxSegmentsFramed）。
        /// </summary>
        private void WidenSegCeil(int all)
        {
            if (all <= segCeil) return;
            segCeil = all > MaxSegmentsFramed ? MaxSegmentsFramed : all;
        }

        /// <summary>
        /// 续传底数在「总数 = all」这个分母下的落点：底数不许等于总数（那等于凭空宣布 100%，
        /// 最后一格留给引擎自己收口），也不许超过总数。
        /// </summary>
        private int FloorFor(int all)
        {
            if (DoneFloor <= 0 || all <= 0) return 0;
            int cap = all > 1 ? all - 1 : all;
            return DoneFloor > cap ? cap : DoneFloor;
        }

        /// <summary>从一行输出里抽取进度；返回 true 表示这行是进度帧（不再进日志）。</summary>
        public bool Feed(string line, out string speedText)
        {
            speedText = "";
            if (string.IsNullOrEmpty(line)) return false;

            // 流信息行优先：「60 Segments」是分片总数唯一的提前来源，只补空位。
            // 已经拿到过计数帧（Total>0）就以帧为准，不再被后出现的别的轨带偏
            if (Total <= 0 && line.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                Match mseg = RxSegments.Match(line);
                if (mseg.Success)
                {
                    int segAll;
                    if (int.TryParse(mseg.Groups[1].Value, out segAll) && segAll > 0 && segAll <= MaxSegmentsFramed)
                    {
                        Total = segAll;
                        // 续传：这一行只是补总数，不能让已落盘的底数被打回 0
                        Done = FloorFor(segAll);
                        Pct = segAll > 0 ? Done * 100.0 / segAll : 0;
                        // F-4：流信息行已经证实了真实总片数，裸计数路径的护栏同步放宽
                        WidenSegCeil(segAll);
                    }
                }
            }

            // 重定向后引擎的进度帧之间既无 \n 也无 \r，832 帧会粘成一条几十 KB 的长行（实测 86KB）。
            // 只解析行尾窗口、且只认窗口里最后一个帧 —— 那才是最新状态；
            // 早先取行内首个匹配，于是长行永远定格在 0/64 0.00%，界面只剩「0 和完成」两档。
            string tail = line.Length > 4096 ? line.Substring(line.Length - 4096) : line;

            MatchCollection frames = RxFrame.Matches(tail);
            if (frames.Count > 0)
            {
                Match f = frames[frames.Count - 1];
                int done;
                int all;
                double pct;
                int.TryParse(f.Groups[1].Value, out done);
                int.TryParse(f.Groups[2].Value, out all);
                double.TryParse(f.Groups[3].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out pct);
                if (all > 0 && all <= MaxSegmentsFramed) { WidenSegCeil(all); Apply(done, all); }
                else ApplyPct(pct);
                // 速率/ETA 只从「这一帧之后」的残余片段里取：长行前半段的速度早已过时，
                // 全行匹配会把开头的 0.00Bps 一直贴在界面上
                string rest = tail.Substring(f.Index + f.Length);
                if (rest.Length > 96) rest = rest.Substring(0, 96);
                // 速度兜底只回看本帧前后各 96 字符：整段 tail 回看会把很久以前的旧速率重新贴到界面上
                int nearStart = f.Index - 96;
                if (nearStart < 0) nearStart = 0;
                string near = tail.Substring(nearStart, f.Index + f.Length - nearStart);
                TakeSpeed(rest, near);
                TakeEta(rest);
                TakeSize(tail);
                speedText = Speed;
                return true;
            }

            // 裸分片计数（不带 % 的简化面板）：保留兼容，但含 URL 的行直接判否 ——
            // 下载地址是这种行里唯一会大量出现「数字/数字」的东西
            if (line.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                Match mc = RxCount.Match(tail);
                if (mc.Success)
                {
                    int done;
                    int all;
                    bool okDone = int.TryParse(mc.Groups[1].Value, out done);
                    bool okAll = int.TryParse(mc.Groups[2].Value, out all);
                    // 三条同时成立才算分片计数：都能解析、已完成不超过总数、总数在合理量级。
                    // 少任何一条，"202612061038/64649"、"1/2 补片" 这类数字串都会冒充进度
                    if (okDone && okAll && done <= all && all > 0 && all <= MaxSegmentsFramed)
                    {
                        // F-4：护栏按已观测值自适应。超出当前 segCeil 时先不判否，
                        // 而要「连续两帧给出同一个总片数」才认 —— URL 里的时间戳/目录号
                        // 每行都在变，撞不出两帧一致；真实分片总数则恒定。
                        bool accept = all <= segCeil;
                        if (!accept)
                        {
                            if (segLooseProbe == all) { WidenSegCeil(all); accept = true; }
                            else segLooseProbe = all;
                        }
                        if (accept)
                        {
                            segLooseProbe = 0;
                            Apply(done, all);
                            TakeSpeed(tail, tail);
                            TakeEta(tail);
                            TakeSize(tail);
                            speedText = Speed;
                            return true;
                        }
                    }
                }
            }

            // 纯百分比帧（合并/混流阶段引擎只刷 %，不给分片计数）
            Match mp = RxPct.Match(tail);
            if (mp.Success)
            {
                double pct;
                double.TryParse(mp.Groups[1].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out pct);
                ApplyPct(pct);
                TakeSpeed(tail, tail);
                TakeSize(tail);
                speedText = Speed;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 口径统一：只要这一帧给出了「已完成/总数」，就以分片计数为准，
        /// 不再采信同帧的百分比（RE 会同时刷出子任务 100.0% 之类），
        /// 否则会出现 Done&lt;Total 却显示 100.0% 的自相矛盾。
        /// </summary>
        private void Apply(int done, int all)
        {
            Total = all;
            Done = done > all ? all : done;
            // 续传防倒退：引擎续传时从 0 重报「done/总数」，已落盘的底数当前最低进度
            int floor = FloorFor(all);
            if (Done < floor) Done = floor;
            Pct = Total > 0 ? Done * 100.0 / Total : 0;
            LastFrameAt = DateTime.Now;
            // 满 100 就是收口帧：速率和剩余时间都是「还在跑」才成立的信息，留着只会误导
            if (Pct >= 100) { Speed = ""; Eta = ""; }
        }

        /// <summary>
        /// 纯百分比帧：合并/后处理阶段只会刷 %。进度满 100 时分片计数一并拉齐，
        /// 避免出现「46/51 但 100.0%」这种自相矛盾的读数。
        /// </summary>
        private void ApplyPct(double pct)
        {
            // 下载阶段只要已经拿到过「N/M」基准，纯百分比帧一律不采信：
            // RE 下载途中会刷子任务自己的 100.0%，采纳它会把进度条顶满再打回来（界面抽一下）
            if (!PostPhase && Total > 0) return;
            // 引擎偶尔给出本段内的相对百分比或略超 100 的数：越界就地夹住，别让它顶穿进度条
            if (pct > 100) pct = 100;
            if (pct < 0) pct = 0;
            Pct = pct;
            if (pct >= 100 && Total > 0 && Done < Total) Done = Total;
            LastFrameAt = DateTime.Now;
            if (Pct >= 100) { Speed = ""; Eta = ""; }
        }

        private void TakeSpeed(string primary, string fallback)
        {
            string spd = PickSpeed(primary);
            if (spd.Length == 0) spd = PickSpeed(fallback);
            if (spd.Length > 0) Speed = spd;
            // 收口帧只给总量、没有速率；不清空的话上一帧的速度会一直挂在「完成」上
            if (Pct >= 100) Speed = "";
        }

        private static string PickSpeed(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            MatchCollection ms = RxSpeed.Matches(text);
            if (ms.Count == 0) return "";
            Match m = ms[ms.Count - 1];
            double val;
            double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out val);
            // 0.00Bps 是引擎「刚建连还没收到数据」时的占位，显示出来只是噪声
            if (!(val > 0)) return "";
            string unit = m.Groups[2].Success ? m.Groups[2].Value.ToUpperInvariant() + "B" : "B";
            return m.Groups[1].Value + " " + unit + "/s";
        }

        private void TakeEta(string text)
        {
            Match m = RxEta.Match(text);
            if (!m.Success) return;
            string v = m.Groups[1].Value;
            // 引擎还没算出 ETA 时给的是 --:--:--，显示出来等于没有
            Eta = v.IndexOf("-", StringComparison.Ordinal) >= 0 ? "" : v;
            if (Pct >= 100) Eta = "";
        }

        private void TakeSize(string text)
        {
            MatchCollection zs = RxSize.Matches(text);
            if (zs.Count == 0) return;
            Match mz = zs[zs.Count - 1];
            Size = mz.Groups[1].Value + " " + mz.Groups[2].Value.ToUpperInvariant() + "B";
        }

        /// <summary>
        /// 用「临时目录已落盘分片数」反推进度：某些流（实测 fMP4 + AES-128）引擎的分片计数帧
        /// 全程停在 0/N，只有落盘文件数才是真的。总数未知时不猜。
        /// </summary>
        public bool SyncDone(int fromDisk)
        {
            if (Total <= 1 || fromDisk <= 0) return false;
            // 兜底永远不给 100%：Total 只统计主轨分片，临时目录里还会有音频/字幕分片，
            // 数冒了就会把「还在跑」画成「已完成」。最后一格留给引擎自己收口
            int cap = Total > 1 ? Total - 1 : Total;
            // 盘上的片子已经不少于总数：主轨其实下完了，剩下的交还给引擎收口
            bool capped = fromDisk > cap;
            if (capped) fromDisk = cap;
            if (fromDisk <= Done) return false;
            Done = fromDisk;
            // 盘上计数同样构成底数：之后再收到更小的 done 帧，进度也不回退
            DoneFloor = Done;
            Pct = Done * 100.0 / Total;
            // 封顶时速率和剩余时间都失去意义（剩余的是后处理，不是下载），别挂在界面上误导
            if (capped || Pct >= 100) { Speed = ""; Eta = ""; }
            return true;
        }

        /// <summary>
        /// 续传起点：起跑前盘上已有的分片数。引擎续传时会从 1 重新报「done/总数」，
        /// 没有起点就会看到 0% → 一下跳到几十%（「从 0 重头跳」）；
        /// 写进 DoneFloor 后它同时是单调下限，之后任何更小的值都被抬回。
        /// 总数未知时只记底数，等「N/M」帧给出分母再落成百分比。
        /// </summary>
        public bool SeedDone(int fromDisk)
        {
            if (fromDisk <= 0) return false;
            if (fromDisk <= DoneFloor) return false;
            DoneFloor = fromDisk;
            if (Total > 0)
            {
                int cap = Total > 1 ? Total - 1 : Total;
                int d = DoneFloor > cap ? cap : DoneFloor;
                if (d > Done) { Done = d; Pct = Done * 100.0 / Total; }
            }
            else if (fromDisk > Done)
            {
                Done = fromDisk;
            }
            if (Pct >= 100) { Speed = ""; Eta = ""; }
            return true;
        }

        public int PercentInt
        {
            get
            {
                double p = Pct;
                if (p < 0 && Total > 0) p = Done * 100.0 / Total;
                if (p < 0) return 0;
                if (p > 100) p = 100;
                return (int)Math.Floor(p);
            }
        }

        public string Text
        {
            get
            {
                string s = MainText;
                if (!string.IsNullOrEmpty(Speed)) s += "   ·   " + Speed;
                return s;
            }
        }

        /// <summary>
        /// 界面主行只放「进度 + 总大小」，速率交给右侧独立的速度标签：
        /// 早先两者挤在同一行，总量和速率混排，用户分不清 1.95GB 是速度还是体积。
        /// </summary>
        public string MainText
        {
            get
            {
                double p = Pct;
                if (p < 0 && Total > 0) p = Done * 100.0 / Total;
                if (p > 100) p = 100;
                string pctText = p < 0 ? "--" : p.ToString("0.0");
                string s = Done + "/" + (Total > 0 ? Total.ToString() : "?") + "   " + pctText + "%";
                if (!string.IsNullOrEmpty(Size)) s += "   ·   共 " + Size;
                // 剩余时间只在没跑完时显示：完成态再挂一个 ETA 会让人以为它还在跑
                if (!string.IsNullOrEmpty(Eta) && p < 100) s += "   ·   剩 " + Eta;
                return s;
            }
        }
    }

    public sealed class JobRunner : IDisposable
    {
        private static readonly Regex RxAnsi = new Regex("\\x1B\\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

        private Process proc;
        private IntPtr job = IntPtr.Zero;
        private Thread thOut;
        private Thread thErr;
        // Start() 传入的日志器：Stop() 也要写一行「已连带终止 N 个子进程」，故提升为字段
        private Logger log;
        private readonly object gate = new object();
        private readonly Queue<LineItem> queue = new Queue<LineItem>();
        private volatile bool killed = false;
        // 本次任务累计被丢弃的日志行数（D10）：只在队列爆掉时累加，供任务结束时如实汇报
        private int droppedLines = 0;
        // P2-6/P3-5：超长无换行行被按边界拆分的次数，计入诊断（正常任务应为 0 或个位数，
        // 突然变多说明引擎在吐无换行的巨行，是进度解析失准的前兆）
        private int longLineSplits = 0;

        /// <summary>本次任务中「超长无换行行」被按边界拆分的次数（P3-5 可观测项）。</summary>
        public int LongLineSplits
        {
            // 两个输出泵线程都可能递增，用 Interlocked 读取，避免读到撕裂值
            get { return Interlocked.CompareExchange(ref longLineSplits, 0, 0); }
        }

        // 输出队列的硬上限与队首保留行数（P1-1）：
        // 正常下载峰值也就几百行，2 万行足够覆盖一次突发；队首那 400 行是命令行/版本/参数，
        // 是复盘的第一手材料，无论队列怎么降级都不许丢。
        private const int QueueMax = 20000;
        private const int QueueKeepHead = 400;

        // ===== 停止路径拆分（P0-4）=====
        // 早前 Stop() 把 Kill / WaitForExit(5000) / Join(1500)*2 全压在 UI 线程上：
        // 混流阶段点「暂停」界面会僵住 5 秒以上，用户以为程序死了。
        // 现在 RequestStop() 只在 UI 线程发信号，真正的等待与回收交给后台 stop 线程（StopCore），
        // UI 一拍都不阻塞，收尾进度由 StopCompleted 回报。
        private volatile bool stopRequested = false;
        private volatile bool stopDone = false;
        private volatile bool disposeAfterStop = false;
        // Dispose 幂等标记：UI 与收尾路径都可能调过来，释放动作只做一次
        private volatile bool disposed = false;
        private Thread thStop;
        // 收尾线程只允许起一条：UI 线程与关窗路径可能同一拍进来，判空与建线程必须在同一把锁里做
        private readonly object stopGate = new object();

        // 输出泵线程是否异常中断过（P1-1）：读管道失败等于日志静默断流，必须能回报给用户
        private volatile bool pumpError = false;

        /// <summary>本次任务累计丢弃的行数（队列上限 20000 行时丢弃最旧部分）。</summary>
        public int DroppedLines
        {
            get { lock (gate) { return droppedLines; } }
        }

        public int ExitCode = -1;
        public int Pid = 0;
        public string StartedUtc = "";

        public bool IsRunning
        {
            get
            {
                try { return proc != null && !proc.HasExited; }
                catch (Exception __ex) { Note.Swallow(__ex); return false; }
            }
        }

        public bool HasExited
        {
            get
            {
                if (proc == null) return true;
                try { return proc.HasExited; }
                catch (Exception __ex) { Note.Swallow(__ex); return true; }
            }
        }

        public bool Start(string exe, BuiltArgs b, string workDir, Logger log)
        {
            // 参数名与字段同名：显式 this. 赋值，供 Stop() 记录子进程连带终止条数
            this.log = log;
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = JoinArgs(b.Args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.WorkingDirectory = workDir;
            // 引擎是控制台程序，stdout/stderr 被重定向后一般按【系统 OEM 代码页】输出（简中 936），
            // 但不同版本/不同构建也可能直接吐 UTF-8。任何「预先指定一种编码」的做法都会在其中
            // 一种情况下把中文解成乱码：早前固定 UTF8 → "����ض���"，固定 GBK → "鐜板湪"。
            // 所以这里不再给 StreamReader 指定编码，而是直接读原始字节流，由 Enc.DecodeLine
            // 逐行判定「是不是合法 UTF-8」，不是再按 ANSI 解（见 Core\Enc.cs）。
            // 注意：必须读 .BaseStream —— StandardOutputEncoding 只影响 StreamReader，
            // 而按行判定的前提是拿到未解码的原始字节。

            proc = new Process();
            proc.StartInfo = psi;
            proc.EnableRaisingEvents = false;

            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                if (log != null) log.Err("启动引擎失败：" + ex.Message);
                try { proc.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); } 
                proc = null;
                ExitCode = -1;
                return false;
            }

            Pid = proc.Id;
            StartedUtc = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            // P3-2/P3-5：进程启动关键路径留痕（PID + 工作目录），与账本的「任务开口」行可对上
            if (log != null)
                log.Diag("引擎进程已启动 pid=" + Pid
                    + " exe=" + (exe == null ? "" : Path.GetFileName(exe))
                    + " 工作目录=" + (workDir == null ? "" : workDir), "JobRunner.Start");

            // 立刻关掉 stdin：GUI 没有任何交互输入通道，引擎若要选轨/确认会直接读到 EOF 报错退出，
            // 而不是无限期等待（D3）
            try { proc.StandardInput.Close(); } catch (Exception __ex) { Note.Swallow(__ex); }

            job = Native.CreateKillOnCloseJob();
            if (job != IntPtr.Zero)
            {
                bool ok = Native.AssignProcessToJobObject(job, proc.Handle);
                if (!ok && log != null) log.Diag("AssignProcessToJobObject 失败", "JobRunner");
            }

            // 先取局部 reader 再由闭包捕获：否则 Pump 线程被调度时才解引用 proc 字段，
            // 与 Dispose 的 proc=null 竞态会抛到后台线程，未处理异常直接崩掉整个进程（D4）
            Stream stdOut = proc.StandardOutput.BaseStream;
            Stream stdErr = proc.StandardError.BaseStream;

            thOut = new Thread(delegate () { Pump(stdOut, false); });
            thOut.IsBackground = true;
            thOut.Name = "re-stdout";
            thOut.Start();

            thErr = new Thread(delegate () { Pump(stdErr, true); });
            thErr.IsBackground = true;
            thErr.Name = "re-stderr";
            thErr.Start();

            return true;
        }

        private static string JoinArgs(List<string> args)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(Rem.Core.ArgQ.Quote(args[i]));
            }
            return sb.ToString();
        }

        //  已废弃：原先在这里按 OEM 代码页给管道指定编码（固定一种编码必然在另一种输出下乱码）。
        //  现在改由 Enc.DecodeLine 按原始字节逐行判定，保留此注释说明历史成因，避免有人"补回来"。

        private void Pump(Stream stream, bool isErr)
        {
            try
            {
                PumpCore(stream, isErr);
            }
            catch (Exception __ex)
            {
                // 泵线程的任何未处理异常都会终止整个进程（net48 默认策略），必须兜底留痕（D4）
                Note.Swallow(__ex);
                // P1-1：早前这里只有 Note.Swallow —— 读管道一旦失败，界面上表现为
                // 「进度还在动、日志却再也不出字」，而磁盘上也没有任何痕迹。
                // 现在置标记 + 往队列里补一行红字 + 落诊断日志，让断流这件事一定能被看见。
                pumpError = true;
                try
                {
                    Enqueue("[读取引擎输出失败] " + (isErr ? "stderr" : "stdout") + " 读取线程已退出："
                        + __ex.GetType().Name + "：" + __ex.Message + "（本次任务的日志可能不完整）", true);
                }
                catch (Exception ex2) { Note.Swallow("JobRunner.Pump.Enqueue", ex2); }
                if (log != null)
                {
                    log.Diag("泵线程异常(" + (isErr ? "stderr" : "stdout") + ")：" + __ex.Message + "\r\n" + __ex.StackTrace,
                        "JobRunner.Pump");
                }
            }
        }

        /// <summary>
        /// 按字节读取引擎输出并切行：先断言「这行字节是不是合法 UTF-8」，合法按 UTF-8 解，
        /// 否则按系统 ANSI(OEM) 解，最后统一过 Enc.Repair 兜底（见 Core\Enc.cs）。
        /// 逐行而不是逐块判定，才能避免整段输出被一个坏字节带偏；
        /// 行边界只认 0x0A / 0x0D —— UTF-8 与 GBK 的多字节尾字节都不会落到这两个值。
        /// </summary>
        private void PumpCore(Stream stream, bool isErr)
        {
            byte[] buf = new byte[4096];
            byte[] line = new byte[8192];
            int len = 0;
            while (true)
            {
                int n;
                try { n = stream.Read(buf, 0, buf.Length); }
                catch (Exception __ex) { Note.Swallow(__ex); break; }
                if (n <= 0) break;
                for (int i = 0; i < n; i++)
                {
                    byte b = buf[i];
                    if (b == 0x0A || b == 0x0D)
                    {
                        if (len > 0)
                        {
                            Push(Enc.DecodeLine(line, 0, len), isErr);
                            len = 0;
                        }
                        continue;
                    }
                    if (len >= line.Length)
                    {
                        byte[] bigger = new byte[line.Length * 2];
                        Buffer.BlockCopy(line, 0, bigger, 0, line.Length);
                        line = bigger;
                    }
                    line[len++] = b;
                }
                // 引擎偶发吐超长单行（无换行的整段 JSON / 大段 m3u8）：到点就先吐出去，
                // 不能让它把缓冲区涨到爆内存
                if (len > 65536)
                {
                    // P2-6：切点优先落在语义边界（ASCII 空白 / 制表符 / 逗号 / 竖线）之后，
                    // 尽量让被切开的超长无换行行仍保住完整字段；找不到边界再退回 UTF-8 字符边界。
                    // 原来只按 UTF-8 边界硬切，一个进度行会被劈成两段无法解析的半帧。
                    int got = len;
                    int cut = 0;
                    int floor = len - 4096;
                    if (floor < 256) floor = 256;
                    for (int i = len - 1; i >= floor; i--)
                    {
                        byte bb = line[i];
                        if (bb == 0x20 || bb == 0x09 || bb == 0x2C || bb == 0x7C)
                        {
                            cut = i + 1;
                            break;
                        }
                    }
                    if (cut <= 0)
                    {
                        // 没有语义边界：切点必须落在 UTF-8 字符边界上，直接腰斩会把中文字符劈成两半，
                        // DecodeLine 的「整行是否合法 UTF-8」判定就会把这整行错判成 GBK 变乱码
                        cut = len;
                        while (cut > 0 && (line[cut - 1] & 0xC0) == 0x80) cut--;
                    }
                    if (cut <= 0)
                    {
                        Push(Enc.DecodeLine(line, 0, len), isErr);
                        len = 0;
                    }
                    else
                    {
                        Push(Enc.DecodeLine(line, 0, cut), isErr);
                        int rest = len - cut;
                        Buffer.BlockCopy(line, cut, line, 0, rest);
                        len = rest;
                    }
                    // P3-5 可观测：超长行拆分次数进诊断日志（不逐次记，避免刷屏）
                    int splits = Interlocked.Increment(ref longLineSplits);
                    if (splits == 1 || splits % 200 == 0)
                    {
                        // Logger.Diag 是实例方法，这里读字段快照后判空（实例可能已被 Dispose）
                        Logger lg = log;
                        if (lg != null)
                            lg.Diag("引擎输出超长无换行行，已按边界拆分 " + splits
                                + " 次（最近一次：缓冲 " + got + " 字节，切点 " + cut + "）", "JobRunner.Pump");
                    }
                }
            }
            if (len > 0) Push(Enc.DecodeLine(line, 0, len), isErr);
        }

        /// <summary>
        /// 引擎用 Spectre 渲染多行面板时靠 ANSI 光标定位换行，重定向下 ANSI 被禁用，
        /// 两行会粘连成「...HTTP Live Streaming10:19:42.856 INFO : ...」（实测原始字节里确无换行符）。
        /// 这里在行内出现的日志时间戳前补断行，纯展示层修正。
        /// </summary>
        private static readonly Regex RxInlineStamp =
            new Regex(@"(?<=\S)(?=\d{2}:\d{2}:\d{2}\.\d{3} +(?:INFO|WARN|ERRO|ERROR|DBUG|TRCE|FTL))",
                      RegexOptions.Compiled);

        private void Push(string raw, bool isErr)
        {
            string line = raw;
            try
            {
                if (line.IndexOf('\u001B') >= 0) line = RxAnsi.Replace(line, "");
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            line = line.TrimEnd();
            if (line.Length == 0) return;

            // P2-6：原先这里把超长行直接截成「最后 8192 字符」，前半段内容被整段扔掉——
            // 进度帧一旦跨过截断点就只剩半截，后面的解析与界面显示都会丢帧。
            // 现在超长行改为按语义边界拆成多段（一条内容都不丢），再逐段走下面的断行正则与入队。
            if (line.Length > MaxLineChunk)
            {
                PushChunked(line, isErr);
                return;
            }

            try
            {
                if (RxInlineStamp.IsMatch(line))
                {
                    string[] segs = RxInlineStamp.Split(line);
                    for (int i = 0; i < segs.Length; i++)
                    {
                        if (segs[i].Length > MaxLineChunk) PushChunked(segs[i], isErr);
                        else Enqueue(segs[i], isErr);
                    }
                    return;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            Enqueue(line, isErr);
        }

        // P2-6：超长无换行行的拆分参数。MaxLineChunk 是单段字符上限，
        // 段尾回落窗口 ChunkBreakWindow 用来在「字符数上限」之前找最近的语义边界。
        private const int MaxLineChunk = 8000;
        private const int ChunkBreakWindow = 512;
        private static readonly char[] ChunkBreakChars =
            new char[] { ' ', '\t', ',', ';', '|', '}', ']', ')', '/', '"' };

        /// <summary>
        /// 把超长行拆成若干段入日志：段尾优先落在空白 / 逗号 / 括号等语义边界之后，
        /// 这样时间戳、进度数字、URL 片段不会被从中间劈开（劈开会让后续解析拿不到完整字段）。
        /// </summary>
        private void PushChunked(string line, bool isErr)
        {
            int total = line == null ? 0 : line.Length;
            if (total == 0) return;
            int pos = 0;
            int chunks = 0;
            while (pos < total)
            {
                int take = total - pos;
                if (take > MaxLineChunk) take = MaxLineChunk;
                int end = pos + take;
                if (end < total)
                {
                    int floor = end - ChunkBreakWindow;
                    if (floor < pos + 64) floor = pos + 64;
                    for (int i = end - 1; i >= floor; i--)
                    {
                        if (Array.IndexOf(ChunkBreakChars, line[i]) >= 0)
                        {
                            take = i + 1 - pos;
                            break;
                        }
                    }
                }
                Enqueue(line.Substring(pos, take), isErr);
                pos += take;
                chunks++;
            }
            if (chunks > 1)
            {
                // 只记一条汇总：超长行本身可能成片出现，逐段记会把诊断日志刷满
                Logger lg2 = log;
                if (lg2 != null)
                    lg2.Diag("超长行（" + total + " 字符）已按语义边界拆成 " + chunks + " 段入日志", "JobRunner.Push");
            }
        }

        private void Enqueue(string line, bool isErr)
        {
            if (line == null) return;
            line = line.Trim();
            if (line.Length == 0) return;
            lock (gate)
            {
                // 有界背压（P1-1）：队列满了不再「一刀切丢最旧一半」，而是先等消费方把队列取走。
                // 正常情况下独立消费线程几十毫秒就排空，这里几乎不会真的等到；
                // 真等满 2 秒还满着（消费线程异常 / 界面被拖死），才降级丢弃，且只丢普通行：
                // 队首（命令行、版本、参数）与错误行必须留着，否则排障时最关键的几行先没了。
                if (queue.Count >= QueueMax)
                {
                    int waited = 0;
                    while (queue.Count >= QueueMax && waited < 2000)
                    {
                        Monitor.Wait(gate, 50);
                        waited += 50;
                    }
                }
                if (queue.Count >= QueueMax) DropOldestPlainLocked();
                queue.Enqueue(new LineItem(line, isErr));
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>
        /// 队列真的满了才走的降级路径：只丢最旧的普通行，队首 QueueKeepHead 行与全部错误行原样保留。
        /// 调用方必须已持有 gate。返回实际丢弃行数。
        /// </summary>
        private int DropOldestPlainLocked()
        {
            int total = queue.Count;
            if (total <= QueueKeepHead) return 0;
            // 一次丢到 3/4：别每来一行就重建一遍队列
            int target = total - Math.Max(1000, total / 4);
            List<LineItem> keep = new List<LineItem>(target + 16);
            int dropped = 0;
            int seen = 0;
            foreach (LineItem li in queue)
            {
                bool head = seen < QueueKeepHead;
                bool err = li != null && li.IsErr;
                if (!head && !err && keep.Count < target)
                {
                    dropped++;
                    seen++;
                    continue;
                }
                keep.Add(li);
                seen++;
            }
            if (dropped <= 0) return 0;
            queue.Clear();
            for (int i = 0; i < keep.Count; i++) queue.Enqueue(keep[i]);
            droppedLines += dropped;
            queue.Enqueue(new LineItem("[日志过快] 队列已满，已丢弃最旧 " + dropped + " 行普通输出（本次任务累计丢弃 "
                + droppedLines + " 行；首部命令与错误行均已保留，完整内容见日志文件）", true));
            return dropped;
        }

        public List<LineItem> Drain()
        {
            lock (gate)
            {
                if (queue.Count == 0) return null;
                List<LineItem> list = new List<LineItem>(queue);
                queue.Clear();
                // 唤醒因队列满而在 Enqueue 里等待的泵线程（P1-1 有界背压）
                Monitor.PulseAll(gate);
                return list;
            }
        }

        /// <summary>
        /// 批量取行（P1-3）：独立消费线程按批取走，避免一次把上万行全搬进内存再整块灌给界面。
        /// </summary>
        public List<LineItem> DrainBatch(int max)
        {
            lock (gate)
            {
                if (queue.Count == 0) return null;
                int n = (max <= 0 || max > queue.Count) ? queue.Count : max;
                List<LineItem> list = new List<LineItem>(n);
                for (int i = 0; i < n; i++) list.Add(queue.Dequeue());
                Monitor.PulseAll(gate);
                return list;
            }
        }

        /// <summary>本次任务是否有读取线程异常中断过（P1-1）：收尾时要如实告诉用户日志可能不完整。</summary>
        public bool PumpError { get { return pumpError; } }

        /// <summary>
        /// 请求停止（P0-4）：UI 线程只做两件事——置 killed 标记、起一个后台收尾线程，然后立刻返回。
        /// 早前把 Kill/WaitForExit(5000)/Join(1500)*2 全放在 UI 线程，混流阶段点暂停界面会僵住 5 秒以上。
        /// </summary>
        public void RequestStop()
        {
            // killed 必须在起线程之前置真：界面同一拍就可能去读 WasKilled，判断是不是「用户主动停的」
            killed = true;
            stopRequested = true;
            // 只允许一个收尾线程。UI 线程与关窗收尾线程可能同一拍进来，
            // 判空与建线程必须在同一把锁里完成，否则会起出两条 StopLoop 各杀一遍、各释放一次句柄。
            lock (stopGate)
            {
                if (thStop != null) return;
                Thread t = new Thread(StopLoop);
                t.IsBackground = true;
                t.Name = "re-stop";
                thStop = t;
                t.Start();
            }
        }

        private void StopLoop()
        {
            try { StopCore(); }
            catch (Exception ex)
            {
                Note.Swallow("JobRunner.StopCore", ex);
                if (log != null) log.Diag("停止收尾异常：" + ex.Message + "\r\n" + ex.StackTrace, "JobRunner.Stop");
            }
            finally
            {
                stopDone = true;
                // Dispose 期间收尾线程还没死透：句柄由这里统一释放，避免内核句柄泄漏
                if (disposeAfterStop) CloseHandles();
            }
        }

        /// <summary>停止收尾是否已完成（后台 stop 线程已跑完强杀、等回收与读取线程 Join）。</summary>
        public bool StopCompleted { get { return stopDone; } }

        /// <summary>
        /// 等待停止收尾结束（最多 ms 毫秒）。只允许非 UI 线程调用——
        /// UI 线程调它等于把 P0-4 又退回原样（界面照旧僵住）。
        /// </summary>
        public void WaitStop(int ms)
        {
            // 只有真发过停止信号才值得等：单独调 WaitStop 时顺手补一次请求，别干等一个没起的线程
            if (!stopRequested) RequestStop();
            try
            {
                Thread t = thStop;
                if (t != null && t != Thread.CurrentThread) t.Join(ms);
            }
            catch (Exception ex) { Note.Swallow("JobRunner.WaitStop", ex); }
        }

        /// <summary>
        /// 兼容入口：等价于 RequestStop() + 限时 WaitStop()。
        /// 只给非 UI 线程与窗体关闭路径用；UI 线程一律改调 RequestStop()。
        /// </summary>
        [Obsolete("3.2.1 起零调用者：停任务请用 RequestStop()（UI 线程）或 ShutdownCoordinator 的并行停止委托，不要在 UI 线程同步等 6 秒。")]
        public void Stop()
        {
            RequestStop();
            WaitStop(6000);
        }

        /// <summary>
        /// 停止收尾实体（原 Stop() 的同步实现，只在后台 stop 线程里跑）。
        /// 必须让「引擎 + 它的 ffmpeg 等子进程」整棵树退出：
        /// 早前只 proc.Kill() 杀引擎本体——混流阶段的 ffmpeg 子进程会被留下，
        /// 继续占着成品文件与 CPU，且下一次同目录任务会因文件被占用而失败（P1-2）。
        /// 顺序：Job 对象整组终止 → 快照枚举后代自底向上强杀（Job 未生效时的兜底）→ 杀根进程 → 等回收。
        /// </summary>
        private void StopCore()
        {
            killed = true;
            int pid = -1;
            try
            {
                if (proc != null)
                {
                    try { pid = proc.Id; } catch (Exception __ex) { Note.Swallow(__ex); pid = -1; }
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            try
            {
                if (job != IntPtr.Zero)
                {
                    Native.TerminateJobObject(job, 1);
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            // P3-2/P3-5：停止关键路径留痕，便于把「已停止但账本仍开口」的僵尸任务对上号
            if (log != null)
                log.Diag("停止引擎进程 pid=" + pid + "，开始整组终止", "JobRunner.StopCore");

            // 子进程先死：父进程先被杀时，尚未退出的子进程会被过继给 explorer 继续跑
            int childKilled = 0;
            if (pid > 0)
            {
                try { childKilled = Native.KillProcessTree(pid); }
                catch (Exception __ex) { Note.Swallow(__ex); }
            }
            if (childKilled > 0 && log != null) log.Diag("暂停：已连带终止 " + childKilled + " 个子进程", "Stop");

            try
            {
                // P1-5：proc 已经自己退出时这里什么都不要做。早前还有一条 else if (pid > 0) TerminateByPid(pid)，
                // 但进程退出后 pid 会被系统回收复用，拿缓存的 pid 再杀一次，杀掉的是别人家的进程。
                // 引擎本体已退出的情况由上面的 JobObject 整组终止 + KillProcessTree 兜底。
                if (proc != null && !proc.HasExited) proc.Kill();
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            try
            {
                // 强杀后给一个短暂的回收窗口，避免后续 HasExited 仍然为假导致收尾逻辑误判
                if (proc != null && !proc.HasExited) proc.WaitForExit(5000);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            // 等两个读取线程收尾，确认 ffmpeg/引擎的输出管道都已关闭（不再有残留输出线程挂在旧进程上）
            try
            {
                if (thOut != null) thOut.Join(1500);
                if (thErr != null) thErr.Join(1500);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            // P0-4 加固：停止路径的终点必须是「进程真的没了」。Kill 只代表请求送达，
            // 少数情况会杀不动；句柄随后就要被释放，那一步一放进程就彻底脱管成孤儿。
            // 所以这里再确认一次，仍未退出就补一枪并留痕，让人能在诊断日志里对上号。
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    if (log != null) log.Warn(">> 停止：引擎进程未在等待窗口内退出，补发一次终止");
                    try { proc.Kill(); }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                    try { proc.WaitForExit(1000); }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                    if (!proc.HasExited && log != null)
                        log.Diag("停止收尾后引擎仍在运行，句柄即将释放，需人工结束该进程", "JobRunner.StopCore");
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>收尾：等待退出并取退出码。UI 线程调用前应确认 HasExited。</summary>
        [Obsolete("3.2.1 起零调用者：非阻塞收尾请用 TryFinish(out int)，它不会在 UI 线程上等 5 秒。")]
        public int Finish()
        {
            try
            {
                if (proc != null)
                {
                    if (!proc.HasExited)
                    {
                        try { proc.WaitForExit(5000); } catch (Exception __ex) { Note.Swallow(__ex); }
                    }
                    // 超时后仍未退出就如实给 -1，不拿“猜的退出码”冒充结果
                    ExitCode = proc.HasExited ? proc.ExitCode : -1;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); ExitCode = -1; }
            return ExitCode;
        }

        /// <summary>
        /// 非阻塞收尾：进程已退出则取退出码并返回 true；仍在跑返回 false，绝不阻塞调用线程。
        /// UI 线程每拍调一次，替掉原来 Finish() 里最长 5 秒的 WaitForExit（3.5）。
        /// </summary>
        public bool TryFinish(out int code)
        {
            code = ExitCode;
            try
            {
                if (proc == null) return true;
                if (!proc.HasExited) return false;
                ExitCode = proc.ExitCode;
                code = ExitCode;
                return true;
            }
            catch (Exception __ex)
            {
                // 进程对象已回收等异常：按“可收尾”处理，退出码沿用上一次取到的值
                Note.Swallow(__ex);
                code = ExitCode;
                return true;
            }
        }

        /// <summary>两个读取线程是否都已读完并退出（收尾阶段非阻塞判定用，替代 Join(500)*2）。</summary>
        public bool OutputDrained
        {
            get
            {
                try
                {
                    bool a = thOut == null || !thOut.IsAlive;
                    bool b = thErr == null || !thErr.IsAlive;
                    return a && b;
                }
                catch (Exception __ex) { Note.Swallow(__ex); return true; }
            }
        }

        public bool WasKilled { get { return killed; } }

        public void Dispose()
        {
            // P0-4：这里早前无条件 Join(500)*2，调用方多是 UI 线程，暂停/收尾时又白堵 1 秒。
            // 现在调用方线程上一律不 Join：停止收尾线程还活着就把句柄交给它收（见 StopLoop 的 finally），
            // 否则由一条后台回收线程去等读取线程退干净再释放——UI 拿到控制权就返回。
            if (disposed) return;
            disposed = true;
            // 判据用「收尾线程是否已跑完」而不是「线程是否还活着」：stopDone 一旦置真说明强杀、
            // 等回收、Join 读线程都做完了，句柄也已经交出去；此时再看 IsAlive 会把 disposeAfterStop
            // 挂在一个已收口的停止流程上，CloseHandles 就再没人调了（句柄泄漏）。
            Thread t = thStop;
            if (t != null && !stopDone)
            {
                disposeAfterStop = true;
                return;
            }
            try
            {
                Thread d = new Thread(DisposeLoop);
                d.IsBackground = true;
                d.Name = "re-dispose";
                d.Start();
            }
            catch (Exception __ex)
            {
                Note.Swallow(__ex);
                CloseHandles();   // 起不了线程就退化成当场释放，至少不漏句柄
            }
        }

        /// <summary>后台回收：给读取线程一个收尾窗口后再释放句柄，绝不占用 UI 线程。</summary>
        private void DisposeLoop()
        {
            // 停止收尾可能刚好还在跑（Dispose 与 RequestStop 同一拍进来）：先等它收口再碰句柄，
            // 免得两头同时 CloseHandles、或同一份输出队列被两头抽。有上限，绝不无限等。
            int stopDeadline = Environment.TickCount + 2000;
            while (!stopDone && thStop != null && Environment.TickCount < stopDeadline)
                Thread.Sleep(20);
            try
            {
                Thread a = thOut;
                if (a != null && a != Thread.CurrentThread) a.Join(300);
                Thread b = thErr;
                if (b != null && b != Thread.CurrentThread) b.Join(300);
                // P3-3：Join(300) 回来不等于读取线程已经退出——混流收尾阶段管道里还压着最后几行，
                // 早前这里紧接着 CloseHandles()，句柄一关管道就断，尾部输出被吞掉，Pump 还会把
                // IOException 记成"读取中断"。所以先确认泵线程真的退干净，最多再等 1.7 秒（合计约 2 秒），
                // 仍未退出才放弃等待照常释放，绝不无限等。
                int deadline = Environment.TickCount + 1700;
                while (!PumpsExited() && Environment.TickCount < deadline)
                    Thread.Sleep(50);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            CloseHandles();
        }

        /// <summary>
        /// 两个读取线程是否都已退出（P3-3）。调用线程自身也算"不是障碍"，
        /// 避免在泵线程内部触发回收时把自己永远算成活着的那个。
        /// </summary>
        private bool PumpsExited()
        {
            try
            {
                Thread a = thOut;
                Thread b = thErr;
                bool ao = a == null || a == Thread.CurrentThread || !a.IsAlive;
                bool bo = b == null || b == Thread.CurrentThread || !b.IsAlive;
                return ao && bo;
            }
            catch (Exception __ex) { Note.Swallow(__ex); return true; }
        }

        /// <summary>释放进程与 Job 句柄（不 Join 任何线程，幂等，任何线程都可调用）。</summary>
        private void CloseHandles()
        {
            try
            {
                if (job != IntPtr.Zero)
                {
                    Native.CloseHandle(job);
                    job = IntPtr.Zero;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            try
            {
                if (proc != null)
                {
                    proc.Dispose();
                    proc = null;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }
    }
}
