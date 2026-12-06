// =====================================================================
//  Services\JobStore.cs — 任务队列模型与持久化（<数据目录>\jobs.json）
//  一条队列项 = 一次下载任务：链接、名字、保存目录、状态、进度、产物路径。
//  今日队列 / 历史任务两个页签都从这里取数据，只有「今天创建」的才算今日。
// =====================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Rem.Core;

namespace Rem.Services
{
    /// <summary>队列项状态（这几个字符串要落盘，改名会让旧记录读不出来，别动）</summary>
    public static class JobState
    {
        public const string Queued = "queued";
        public const string Running = "running";
        public const string Done = "done";
        public const string Fail = "fail";
        public const string Stopped = "stopped";
    }

    /// <summary>一个排队 / 跑过 / 跑完的任务。运行期字段（Post、Phase）不落盘。</summary>
    public sealed class JobItem
    {
        public string Id = "";
        public string Url = "";
        public string Name = "";
        public string Dir = "";
        /// <summary>产物绝对路径：成功后回填，双击打开与右键删除都靠它</summary>
        public string Path = "";
        public string State = JobState.Queued;
        public DateTime Created = DateTime.Now;
        public DateTime Finished = DateTime.MinValue;
        /// <summary>最近一次进度（0..100），重启后接着显示</summary>
        public int Pct = 0;
        public string Speed = "";
        public string Err = "";
        // 失败详情：引擎最后几条错误行，供「点队列任务 → 主界面下方看详细报错」用（多行，落盘保留）
        public string ErrDetail = "";
        // 运行期标记：右键「继续下载」时置位，让调度器按残片续传（不落盘）
        public bool ResumeWanted;
        public long Size = 0;

        /// <summary>运行期：已进入合并 / 混流阶段，百分比不再按分片涨，界面改用流动显示</summary>
        public bool Post;
        /// <summary>运行期：跳动动画相位，只影响绘制</summary>
        public int Phase;

        public bool IsRunning { get { return State == JobState.Running; } }
        public bool IsQueued { get { return State == JobState.Queued; } }
        public bool IsDone { get { return State == JobState.Done; } }
        public bool IsFail { get { return State == JobState.Fail; } }
        public bool IsStopped { get { return State == JobState.Stopped; } }

        /// <summary>占用队列名额的状态：还在等或在跑</summary>
        public bool IsActive { get { return State == JobState.Queued || State == JobState.Running; } }

        /// <summary>今天创建的算今日队列；昨天没跑完的也留在今日队列里，别让它消失</summary>
        public bool IsToday
        {
            get { return Created.Date >= DateTime.Today || IsActive; }
        }

        /// <summary>列表里显示的名字：没名字时退回链接尾段，不能显示一片空白</summary>
        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(Name)) return Name;
                string u = Url == null ? "" : Url;
                int q = u.IndexOf('?');
                if (q >= 0) u = u.Substring(0, q);
                int s = u.LastIndexOf('/');
                if (s >= 0 && s + 1 < u.Length) u = u.Substring(s + 1);
                return u.Length == 0 ? "（未命名任务）" : u;
            }
        }
    }

    /// <summary>队列仓库：读盘 / 落盘 / 保留上限，全部走原子写（先 .tmp 再替换）。</summary>
    public sealed class JobStore
    {
        /// <summary>总条数上限：内存里再多也没用，列表也翻不过来</summary>
        public const int MaxItems = 500;
        /// <summary>历史只留最近这么多条，超出按创建时间丢最老的</summary>
        public const int KeepHistory = 300;

        public readonly List<JobItem> Items = new List<JobItem>();

        /// <summary>左侧队列小窗宽度（96dpi 设计值），跟着 jobs.json 一起存，下次开机还是这个宽度</summary>
        public int QueueWidth = 232;

        /// <summary>左侧队列小窗是否打开（主框按钮可开关），一并落盘</summary>
        public bool QueueOpen = true;

        /// <summary>同时下载的任务数上限（1 = 老的串行队列；默认 2 = 前台 1 条 + 后台 1 条）</summary>
        public int MaxParallel = 2;

        public static string FilePath
        {
            get { return Path.Combine(AppPaths.DataDir, "jobs.json"); }
        }

        public JobItem ById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i] != null && Items[i].Id == id) return Items[i];
            }
            return null;
        }

        /// <summary>今日队列：按创建时间正序（先来先跑），今天之前没跑完的排在前面</summary>
        public List<JobItem> TodayList()
        {
            List<JobItem> list = new List<JobItem>();
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i] != null && Items[i].IsToday) list.Add(Items[i]);
            }
            list.Sort(CompareCreatedAsc);
            return list;
        }

        /// <summary>历史任务：今天之前创建且已有结论的，按创建时间倒序（最新的在最上面）</summary>
        public List<JobItem> HistoryList()
        {
            List<JobItem> list = new List<JobItem>();
            for (int i = 0; i < Items.Count; i++)
            {
                JobItem it = Items[i];
                if (it == null) continue;
                if (!it.IsToday) list.Add(it);
            }
            list.Sort(CompareCreatedDesc);
            return list;
        }

        private static int CompareCreatedAsc(JobItem a, JobItem b)
        {
            int c = a.Created.CompareTo(b.Created);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Id, b.Id);
        }

        private static int CompareCreatedDesc(JobItem a, JobItem b)
        {
            return -CompareCreatedAsc(a, b);
        }

        /// <summary>
        /// 上次程序被强杀 / 断电时，跑着的那条会停在 running；启动时归成「已暂停」，
        /// 否则队列会误以为还有任务在跑，后面的永远不推进。
        /// </summary>
        public void Normalize()
        {
            for (int i = 0; i < Items.Count; i++)
            {
                JobItem it = Items[i];
                if (it == null) continue;
                if (it.State == JobState.Running) it.State = JobState.Stopped;
                if (string.IsNullOrEmpty(it.Id)) it.Id = Guid.NewGuid().ToString("N");
            }
        }

        /// <summary>超出上限时丢最老的历史项（在跑 / 在排的一律不动）</summary>
        public void TrimToLimit()
        {
            List<JobItem> history = new List<JobItem>();
            for (int i = 0; i < Items.Count; i++)
            {
                JobItem it = Items[i];
                if (it != null && !it.IsActive) history.Add(it);
            }
            history.Sort(CompareCreatedAsc);   // 最老的在前，从头开始丢
            int remove = Items.Count - MaxItems;
            for (int i = 0; i < history.Count && remove > 0; i++)
            {
                Items.Remove(history[i]);
                remove--;
            }
            if (Items.Count > MaxItems)
            {
                // 极端情况（全是在跑的项）兜底：从最早的开始砍
                while (Items.Count > MaxItems) Items.RemoveAt(0);
            }
        }

        public static JobStore Load(Logger log)
        {
            JobStore s = new JobStore();
            try
            {
                string p = FilePath;
                if (!File.Exists(p)) return s;
                JVal j = JVal.Parse(File.ReadAllText(p, Encoding.UTF8));
                if (j == null || j.Kind != JKind.Object) return s;

                s.QueueWidth = j.GetInt("queueWidth", s.QueueWidth);
                s.QueueOpen = j.GetBool("queueOpen", s.QueueOpen);
                s.MaxParallel = j.GetInt("maxParallel", s.MaxParallel);
                if (s.MaxParallel < 1) s.MaxParallel = 1;
                if (s.MaxParallel > 4) s.MaxParallel = 4;
                List<JVal> arr = j.GetArr("jobs");
                if (arr != null)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        JVal o = arr[i];
                        if (o == null || o.Kind != JKind.Object) continue;
                        JobItem it = new JobItem();
                        it.Id = o.GetStr("id", "");
                        it.Url = o.GetStr("url", "");
                        it.Name = o.GetStr("name", "");
                        it.Dir = o.GetStr("dir", "");
                        it.Path = o.GetStr("path", "");
                        it.State = o.GetStr("state", JobState.Queued);
                        it.Speed = o.GetStr("speed", "");
                        it.Err = o.GetStr("err", "");
                        it.ErrDetail = o.GetStr("errDetail", "");
                        it.Pct = o.GetInt("pct", 0);
                        it.Size = (long)o.GetDouble("size", 0);
                        it.Created = ParseTime(o.GetStr("created", ""), DateTime.Now);
                        it.Finished = ParseTime(o.GetStr("finished", ""), DateTime.MinValue);
                        if (it.Id.Length == 0) it.Id = Guid.NewGuid().ToString("N");
                        s.Items.Add(it);
                    }
                }
                s.Normalize();
            }
            catch (Exception ex)
            {
                if (log != null) log.Diag("任务队列读取失败：" + ex.Message, "JobStore.Load");
            }
            return s;
        }

        public void Save(Logger log)
        {
            string tmp = FilePath + ".tmp";
            try
            {
                TrimToLimit();
                JVal j = JVal.NewObj();
                j.Set("app", "REM-GUI");
                j.Set("ver", Program.Version);
                j.Set("queueWidth", QueueWidth);
                j.Set("queueOpen", QueueOpen);
                j.Set("maxParallel", MaxParallel);
                JVal arr = JVal.NewArr();
                for (int i = 0; i < Items.Count; i++)
                {
                    JobItem it = Items[i];
                    if (it == null) continue;
                    JVal o = JVal.NewObj();
                    o.Set("id", it.Id);
                    o.Set("url", it.Url);
                    o.Set("name", it.Name);
                    o.Set("dir", it.Dir);
                    o.Set("path", it.Path);
                    o.Set("state", it.State);
                    o.Set("pct", it.Pct);
                    o.Set("speed", it.IsRunning ? "" : it.Speed);
                    o.Set("err", it.Err);
                    o.Set("errDetail", it.ErrDetail);
                    o.Set("size", (double)it.Size);
                    o.Set("created", it.Created.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    if (it.Finished > DateTime.MinValue)
                        o.Set("finished", it.Finished.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    arr.Add(o);
                }
                j.Set("jobs", arr);
                File.WriteAllText(tmp, j.ToJson(), new UTF8Encoding(false));
                Fs.TryDeleteFile(FilePath);
                File.Move(tmp, FilePath);
            }
            catch (Exception ex)
            {
                if (log != null) log.Diag("任务队列写入失败：" + ex.Message, "JobStore.Save");
                Fs.TryDeleteFile(tmp);
            }
        }

        private static DateTime ParseTime(string s, DateTime def)
        {
            if (string.IsNullOrEmpty(s)) return def;
            DateTime t;
            if (DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out t)) return t;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) return t;
            return def;
        }
    }
}
