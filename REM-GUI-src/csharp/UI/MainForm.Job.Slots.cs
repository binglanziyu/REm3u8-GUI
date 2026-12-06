using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Rem.Core;
using Rem.Engine;
using Rem.Services;

namespace Rem.UI
{
    /// <summary>
    /// 并行下载槽（多任务同时下载）。
    ///
    /// 设计取舍：前台那条链路（currentItem + runner + 预检 + 自动补片 + 横幅）逻辑非常重，
    /// 直接把它复制成 N 份会同时放大状态机面积和回归风险。这里改成「前台 1 条 + 后台 N 条」：
    /// - 前台：仍然是老链路，预检 / 自动补片 / 续传探测 / 进度横幅全保留，永远是队列里的第一条；
    /// - 后台：「起跑 → 收行 → 判定 → 坏片补片 → 收尾」闭环。补片与前台同口径
    ///   （1/2 重新拉清单、保留已下载分片只补缺的；2/2 用相邻分片顶替后再合并），
    ///   状态机挂在每条槽自己身上，互不串台；补片也救不回来时才判失败并把原因写进 ErrDetail。
    /// 这样 MaxParallel=1 时行为与老版本完全一致，>1 时才多出后台槽。
    /// </summary>
    public sealed partial class MainForm
    {
        private sealed class BgSlot
        {
            public JobItem Item;
            public JobRunner Runner;
            public readonly Progress Prog = new Progress();
            public BuiltArgs Args;
            public string ResumeFile = "";
            public string LogPath = "";   // 这条并行任务的引擎日志，失败时用来抓详细报错
            public DateTime Start = DateTime.MinValue;
            public bool Stopping;     // 用户点了「暂停」
            public bool Cancelling;   // 用户点了「取消」
            public int Seq;
            public string LastErr = "";
            public readonly List<string> Tail = new List<string>();
            public int PatchStage;    // 坏片补片状态机（每条槽独立）：0 未补 / 1 已续传重拉 / 2 已顶替
            public bool SawFail;      // 引擎吐过失败信号（exit=0 也会出现，只看退出码会误判成功）
            public bool AuthFailed;   // 链接鉴权失效：补片救不了链接，直接跳过状态机
        }

        private readonly List<BgSlot> bgSlots = new List<BgSlot>();
        private int bgSeq = 0;
        // 详情面板在没选中任务时显示"最近一次任务的命令行"
        private string lastCmdText = "";

        /// <summary>同时下载上限（jobs.json 的 maxParallel，1~4）</summary>
        private int MaxParallel
        {
            get { return store == null ? 1 : Math.Max(1, Math.Min(4, store.MaxParallel)); }
        }

        /// <summary>当前在跑的条数：后台槽 + 前台那一条（预检期也算占位，否则会重复起跑）</summary>
        private int RunningCount
        {
            get
            {
                int n = bgSlots.Count;
                if (state == RunState.Running || state == RunState.Precheck) n++;
                else if (currentItem != null && currentItem.IsRunning) n++;
                return n;
            }
        }

        private BgSlot SlotOf(JobItem it)
        {
            if (it == null) return null;
            for (int i = 0; i < bgSlots.Count; i++)
            {
                BgSlot s = bgSlots[i];
                if (s != null && s.Item == it) return s;
            }
            return null;
        }

        private bool IsInBackground(JobItem it)
        {
            return SlotOf(it) != null;
        }

        /// <summary>把一条队列项放进后台槽起跑。resumeTmp 非空表示接着残片下。</summary>
        private bool StartBg(JobItem it, string resumeTmp)
        {
            if (it == null || store == null) return false;
            if (string.IsNullOrEmpty(it.Url))
            {
                FailItem(it, "链接为空");
                return false;
            }
            string exe = ResolveEngineExe();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                FailItem(it, "引擎缺失");
                queueHold = true;
                return false;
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
                Rem.Core.Note.Swallow("Job.Slots:创建保存目录失败", ex);
                FailItem(it, "保存目录不可写：" + ex.Message);
                return false;
            }

            bgSeq++;
            string reLog = Path.Combine(AppPaths.LogDir,
                "re_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_bg" + bgSeq + ".log");

            BuiltArgs args;
            JobRunner r = new JobRunner();
            try
            {
                args = ArgBuilder.Build(cfg, it.Url, dir, it.Name, exe, ff, reLog, resumeTmp, "");
                if (args.TmpRejected.Length > 0)
                    log.Dim(">> 并行任务临时目录不属于本任务，已从头下载：" + args.TmpRejected);
                if (!r.Start(exe, args, dir, null))
                {
                    r.Dispose();
                    FailItem(it, "引擎启动失败");
                    return false;
                }
            }
            catch (Exception ex)
            {
                try { r.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                FailItem(it, "启动失败：" + ex.Message);
                return false;
            }

            BgSlot s = new BgSlot();
            s.Item = it;
            s.Runner = r;
            s.Args = args;
            s.Seq = bgSeq;
            s.Start = DateTime.Now;
            s.ResumeFile = WriteResume(args, resumeTmp);
            s.LogPath = reLog;
            bgSlots.Add(s);

            it.State = JobState.Running;
            it.Name = args.SaveName;
            it.Dir = dir;
            it.Pct = 0;
            it.Speed = "";
            it.Err = "";
            it.ErrDetail = "";
            it.Post = false;
            it.Phase = 0;
            it.Finished = DateTime.MinValue;

            log.Info(">> 并行任务 #" + s.Seq + " 开始：" + args.SaveName
                + "（同时 " + RunningCount + "/" + MaxParallel + " 条）");
            log.Dim(">> " + MaskPreview(args.CommandLine));
            RefreshQueue();
            SaveJobsDebounced();
            RefreshDetail();
            return true;
        }

        /// <summary>每拍调用：收后台日志、刷进度、收尾</summary>
        private void TickBg()
        {
            if (bgSlots.Count == 0) return;
            bool changed = false;
            for (int i = bgSlots.Count - 1; i >= 0; i--)
            {
                BgSlot s = bgSlots[i];
                JobRunner r = s.Runner;
                if (r == null)
                {
                    bgSlots.RemoveAt(i);
                    changed = true;
                    continue;
                }
                try
                {
                    List<LineItem> lines = r.Drain();
                    if (lines != null && lines.Count > 0)
                    {
                        for (int k = 0; k < lines.Count; k++)
                        {
                            LineItem li = lines[k];
                            if (li == null) continue;
                            string speed;
                            s.Prog.Feed(li.Text, out speed);
                            PushTail(s, li.Text);
                            string tag = "[并行" + s.Seq + "] ";
                            if (li.IsErr) log.Warn(tag + li.Text);
                            else log.Dim(tag + li.Text);
                        }
                    }
                    if (s.Item != null && s.Item.IsRunning)
                    {
                        s.Item.Pct = s.Prog.PercentInt;
                        s.Item.Speed = s.Prog.Speed;
                        changed = true;
                    }
                    int code;
                    if (!r.HasExited) continue;
                    if (!r.TryFinish(out code)) continue;
                    // 返回 false = 坏片补片已把这槽重新起跑，槽位继续占用，等下一拍再收行
                    if (!FinishBg(s, code)) continue;
                }
                catch (Exception ex)
                {
                    log.Err(">> 并行任务异常：" + ex.Message);
                    try { if (s.Runner != null) s.Runner.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                    s.Runner = null;
                    if (s.Item != null)
                    {
                        s.Item.Err = "并行任务异常";
                        s.Item.ErrDetail = ex.Message;
                        FailItem(s.Item, "并行任务异常：" + ex.Message);
                    }
                }
                bgSlots.RemoveAt(i);
                changed = true;
            }
            if (changed)
            {
                RefreshQueue();
                SaveJobsDebounced();
                RefreshDetail();
                TryAdvanceQueue();
            }
        }

        private void PushTail(BgSlot s, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            // 只留"像错误"的和最后几行，详情面板够看就行，别把 2 万行日志复制进 jobs.json
            string t = text.Trim();
            bool looksErr = t.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("exception", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("错误", StringComparison.Ordinal) >= 0
                || t.IndexOf("失败", StringComparison.Ordinal) >= 0;
            s.Tail.Add(t);
            if (s.Tail.Count > 40) s.Tail.RemoveAt(0);
            if (looksErr) s.LastErr = t;

            // 失败信号与前台同口径下沉在 FailSignals：引擎对坏片/合并失败一律返回 exit=0，
            // 只看退出码会把该补片的任务判成成功、连带删掉续传与分片
            if (s.AuthFailed) return;
            if (LooksLikeAuthFailure(t)) { s.AuthFailed = true; return; }
            if (LooksLikeEngineFailure(t)) s.SawFail = true;
        }

        /// <summary>收尾；返回 false 表示坏片补片已把这条任务重新起跑，槽位继续占用。</summary>
        private bool FinishBg(BgSlot s, int code)
        {
            JobItem it = s.Item;
            if (it == null || store == null) return true;

            TimeSpan el = DateTime.Now - s.Start;
            if (el.TotalSeconds < 0) el = TimeSpan.Zero;
            bool killed = s.Runner != null && s.Runner.WasKilled;
            string product = FindProduct(it);
            // 只解析不下载（SkipDownload）时本来就不该有产物，不能按"未生成产物"判失败
            bool skipDownload = cfg != null && cfg.SkipDownload;
            bool noProduct = !killed && !skipDownload && product.Length == 0;
            // 失败判定与前台同口径：退出码非 0 / 引擎失败信号（坏片、合并混流失败）/ 该有产物却没有
            bool jobFailed = !killed && !s.Cancelling && (code != 0 || s.SawFail || noProduct);
            bool ok = !killed && !s.Cancelling && code == 0 && !jobFailed
                      && (product.Length > 0 || skipDownload);

            it.Speed = "";
            it.Post = false;
            it.Finished = DateTime.Now;

            if (ok)
            {
                it.State = JobState.Done;
                it.Pct = 100;
                it.Path = product;
                it.Err = "";
                it.ErrDetail = "";
                try
                {
                    FileInfo fi = new FileInfo(product);
                    if (fi.Exists) it.Size = fi.Length;
                }
                catch (Exception __ex) { Note.Swallow(__ex); }
                log.Ok(">> 并行完成 #" + s.Seq + "：" + it.DisplayName + "  耗时 " + FormatDuration(el));
                SetStatus("并行完成：" + it.DisplayName, Theme.Green);
            }
            else if (s.Cancelling)
            {
                it.State = JobState.Fail;
                it.Pct = Math.Max(0, s.Prog.PercentInt);
                it.Err = "已取消";
                it.ErrDetail = BuildTail(s, "用户取消了这条任务");
                RemoveResumeFile(s.ResumeFile);
                log.Warn(">> 并行取消 #" + s.Seq + "：" + it.DisplayName);
                SetStatus("已取消：" + it.DisplayName, Theme.Orange);
            }
            else if (killed && s.Stopping)
            {
                it.State = JobState.Stopped;
                it.Pct = Math.Max(0, s.Prog.PercentInt);
                it.Err = "已暂停（右键「继续」接着下）";
                it.ErrDetail = "";
                log.Warn(">> 并行暂停 #" + s.Seq + "：" + it.DisplayName + "  进度已保留，右键「继续」接着下");
                SetStatus("已暂停：" + it.DisplayName, Theme.Orange);
            }
            else
            {
                string why = code != 0 ? ("退出码 " + code)
                    : (noProduct ? "未生成产物文件" : "引擎报错（坏片或合并失败）");
                // 先补片再判死：补片是"重来一次"，能救回来就不该让用户右键「继续下载」自己动手
                if (TryPatchBg(s, why))
                {
                    // 槽位继续占用：已经把这条任务重新起跑了
                    return false;
                }
                it.State = JobState.Fail;
                it.Pct = Math.Max(0, s.Prog.PercentInt);
                it.Err = why;
                it.ErrDetail = MergeDetail(ReadErrTail(s.LogPath, 16), BuildTail(s, why));
                log.Err(">> 并行失败 #" + s.Seq + "：" + it.DisplayName + "  " + why + "  耗时 " + FormatDuration(el));
                SetStatus("并行失败：" + why, Theme.Red);
            }

            if (s.Runner != null) { try { s.Runner.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); } s.Runner = null; }
            s.Item = it;
            RefreshQueue();
            SaveJobsNow();
            RefreshDetail();
            return true;
        }

        /// <summary>
        /// 并行槽的自动补片，与前台 TryAutoPatch 同口径：状态机存在槽位上，每条任务互不串台。
        /// 1/2 → 同一份参数续跑（引擎按临时目录只补缺的分片，刻意不加 --skip-download：
        /// 本机引擎下它会静默假成功，等于没补）；2/2 → 用前后相邻分片顶替掉残片后再合并。
        /// 返回 true 表示补片已重新起跑。
        /// </summary>
        private bool TryPatchBg(BgSlot s, string reason)
        {
            if (cfg == null || !cfg.AutoPatch) return false;
            if (s.PatchStage >= 2) return false;

            // 鉴权/网络失效不是残片：补片只会拿同一条过期链接再撞一次 403，
            // 白等一轮重试后报同样的错，还容易被误读成源站坏片
            if (s.AuthFailed)
            {
                s.AuthFailed = false;
                log.Warn(">> 并行补片 #" + s.Seq + " 跳过：链接鉴权失效或已过期（HTTP 401/403），补片救不了链接本身的问题，请刷新 Cookie/Header 后重新开始");
                return false;
            }

            string tmp = s.Args == null ? "" : s.Args.TmpDir;
            if (string.IsNullOrEmpty(tmp) || !Directory.Exists(tmp))
            {
                log.Dim(">> 并行补片 #" + s.Seq + "：没有可用的分片目录，跳过");
                return false;
            }

            if (s.PatchStage == 0)
            {
                s.PatchStage = 1;
                s.SawFail = false;
                log.Warn(">> 并行补片 1/2 #" + s.Seq + "：" + reason + "，重新拉取清单，保留已下载分片只补缺的部分");
                return RestartBg(s);
            }

            s.PatchStage = 2;
            s.SawFail = false;
            log.Warn(">> 并行补片 2/2 #" + s.Seq + "：重新下载后仍有缺失，改用前后相邻分片顶替");

            PatchReport pr;
            try
            {
                pr = SegmentPatcher.Patch(tmp, true, log, cfg.PatchPercent);
            }
            catch (Exception ex)
            {
                log.Err(">> 并行补片异常 #" + s.Seq + "：" + ex.Message);
                return false;
            }
            if (pr == null || pr.Patched == 0)
            {
                log.Warn(">> 并行补片 #" + s.Seq + " 结果：" + (pr == null ? "无" : pr.Summary) + "，无法继续");
                return false;
            }
            // 口径：未下载是干净空位（顶替补齐还能续传换回真片），残片才是真坏料，残片率超限才放弃
            if (pr.Bad > 0 || pr.Absent > 0)
            {
                log.Dim(">> 并行补片口径 #" + s.Seq + "：未下载 " + pr.Absent + " 片（无文件，直接顶替）、已落盘残损 "
                        + pr.Bad + " 片（按 AES 长度/Tail 对齐判坏，超残片率上限才放弃）");
            }
            log.Ok(">> 并行补片 #" + s.Seq + " 结果：" + pr.Summary + "，分片已补齐，继续合并");
            return RestartBg(s);
        }

        /// <summary>
        /// 补片续跑：复用同一槽位与同一份参数（url / 目录 / 名字 / 临时分片目录），
        /// 只把引擎重新起跑，日志换新文件、补片状态机保留。不占用新的并发额度。
        /// </summary>
        private bool RestartBg(BgSlot s)
        {
            JobItem it = s.Item;
            if (it == null) return false;

            string exe = ResolveEngineExe();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                log.Err(">> 并行补片 #" + s.Seq + " 启动失败：未找到引擎");
                return false;
            }
            string ff = AppPaths.FindTool(AppPaths.FFmpegName);
            string dir = it.Dir;
            if (string.IsNullOrEmpty(dir)) dir = DefaultSaveDir();
            string tmp = s.Args == null ? "" : s.Args.TmpDir;

            if (s.Runner != null)
            {
                try { s.Runner.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                s.Runner = null;
            }

            bgSeq++;
            string reLog = Path.Combine(AppPaths.LogDir,
                "re_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_bg" + bgSeq + ".log");

            BuiltArgs args;
            JobRunner r = new JobRunner();
            try
            {
                args = ArgBuilder.Build(cfg, it.Url, dir, it.Name, exe, ff, reLog, tmp, "");
                // P1-1 同口径：临时目录不归本任务时 Build 会丢掉它并重建，必须让用户看见原因
                if (args.TmpRejected.Length > 0)
                    log.Warn(">> 并行补片 #" + s.Seq + "：临时目录不属于本任务，已从头下载 " + args.TmpRejected);
                if (!r.Start(exe, args, dir, null))
                {
                    r.Dispose();
                    log.Err(">> 并行补片 #" + s.Seq + " 启动失败：引擎未能起跑");
                    return false;
                }
            }
            catch (Exception ex)
            {
                try { r.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                log.Err(">> 并行补片 #" + s.Seq + " 启动失败：" + ex.Message);
                return false;
            }

            s.Runner = r;
            s.Args = args;
            s.LogPath = reLog;
            s.Start = DateTime.Now;
            s.ResumeFile = WriteResume(args, tmp);
            s.LastErr = "";
            s.Tail.Clear();
            s.Stopping = false;
            s.Cancelling = false;
            s.Prog.Reset();

            it.State = JobState.Running;
            it.Name = args.SaveName;
            it.Dir = dir;
            it.Pct = 0;
            it.Speed = "";
            it.Err = "";
            it.ErrDetail = "";
            it.Post = false;
            it.Finished = DateTime.MinValue;

            log.Info(">> 并行任务 #" + s.Seq + " 补片续跑：" + args.SaveName);
            log.Dim(">> " + MaskPreview(args.CommandLine));
            RefreshQueue();
            SaveJobsDebounced();
            RefreshDetail();
            return true;
        }

        private static string BuildTail(BgSlot s, string why)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(why);
            if (s != null && s.Tail.Count > 0)
            {
                sb.Append("\r\n");
                int from = Math.Max(0, s.Tail.Count - 12);
                for (int i = from; i < s.Tail.Count; i++) sb.Append(s.Tail[i]).Append("\r\n");
            }
            return sb.ToString().Trim();
        }

        private void RemoveResumeFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>右键「暂停」对后台槽：停进程但保留残片，稍后可续传</summary>
        private bool PauseBg(JobItem it)
        {
            BgSlot s = SlotOf(it);
            if (s == null) return false;
            s.Stopping = true;
            try { if (s.Runner != null) s.Runner.Stop(); }
            catch (Exception ex) { log.Err(">> 暂停失败：" + ex.Message); }
            log.Dim(">> 正在暂停并行任务 #" + s.Seq + "：" + (it == null ? "" : it.DisplayName));
            return true;
        }

        /// <summary>右键「取消」对后台槽：停进程并作废续传，任务记失败</summary>
        private bool CancelBg(JobItem it)
        {
            BgSlot s = SlotOf(it);
            if (s == null) return false;
            s.Cancelling = true;
            try { if (s.Runner != null) s.Runner.Stop(); }
            catch (Exception ex) { log.Err(">> 取消失败：" + ex.Message); }
            return true;
        }

        /// <summary>续传用的临时分片目录：读 resume.json 里的 tmp（改动过目录时也能对上）</summary>
        private string ResumeTmpOf(JobItem it)
        {
            try
            {
                string rp = ResumePathOf(it);
                if (string.IsNullOrEmpty(rp) || !File.Exists(rp)) return "";
                JVal j = JVal.Parse(File.ReadAllText(rp, Encoding.UTF8));
                if (j == null || j.Kind != JKind.Object) return "";
                string tmp = j.GetStr("tmp", "");
                if (tmp.Length > 0 && Directory.Exists(tmp)) return tmp;
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return "";
        }

        private bool HasResume(JobItem it)
        {
            try
            {
                string rp = ResumePathOf(it);
                return !string.IsNullOrEmpty(rp) && File.Exists(rp);
            }
            catch (Exception __ex) { Note.Swallow(__ex); return false; }
        }
    }
}
