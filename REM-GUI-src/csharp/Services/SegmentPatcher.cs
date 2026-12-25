// =====================================================================
//  Services\SegmentPatcher.cs — 坏片自动补片：用前后相邻分片顶替缺失分片
//  背景：引擎遇到 403/404 分片，重试耗尽后直接报「分片数量校验不通过 … Failed」，
//        整条任务报废。这里在引擎退出后按清单预期数量核查已下载分片，
//        缺失项用相邻分片（优先前一片，其次后一片）复制顶替，
//        让分片序列恢复连续，再由调用方用同一套参数续跑一次：引擎发现分片已存在会直接跳过
//        下载、只补缺的，齐了就进入合并。刻意不用 --skip-download —— 本机引擎（Beta 20260628）
//        实测在该参数下 exit=0 却零产物，会被当成“完成”进而清掉续传与分片。
//  铁律：只读引擎目录结构 + 复制文件；绝不删除、绝不覆盖已存在的分片。
//  分层：Services 层，仅依赖 System.*，不引用 UI / Engine 控件类型。
// =====================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Rem.Core;

namespace Rem.Services
{
    /// <summary>单个缺失分片的补片记录。</summary>
    public sealed class PatchItem
    {
        public string Dir = "";
        public int Index = -1;
        public string SourceName = "";
        public string TargetName = "";
        public bool Done = false;
        public string Reason = "";
    }

    /// <summary>一次补片的汇总结果。</summary>
    public sealed class PatchReport
    {
        public int Total = 0;       // 预期分片总数（各流累加）
        public int Present = 0;     // 本来就在的
        public int Missing = 0;     // 缺失的（未下载 + 已落盘残损）
        public int Absent = 0;      // 缺失里「磁盘上压根没有」的部分
        public int Bad = 0;         // 缺失里「文件在盘上但残损」的部分
        public int Patched = 0;     // 已用相邻分片补上的（有损）
        public int Failed = 0;      // 缺了但找不到可用相邻分片
        public int Skipped = 0;     // 残片过多、按策略放弃补的
        public int Isolated = 0;    // 隔离模式：本次已隔离（坏片/残留 .tmp 移走）待重下的索引数
        public List<PatchItem> Items = new List<PatchItem>();
        public List<string> Evidence = new List<string>();   // 留证名单（被顶替/被隔离的文件名），替代落盘 .bad
        public string Summary = "";

        public bool Changed { get { return Patched > 0 || Isolated > 0; } }
        /// <summary>无损地补齐了吗：不缺片、没放弃、没补失败。</summary>
        public bool Complete { get { return Missing == 0 && Failed == 0 && Skipped == 0; } }
        /// <summary>有损补齐：确实顶替上了片，但仍有补不上/被放弃的缺口——成片画面会重复且不完整。</summary>
        public bool Lossy { get { return Patched > 0 && (Failed > 0 || Skipped > 0); } }
        /// <summary>补完还剩多少片没有真实内容（补不上 + 被放弃）。</summary>
        public int Remain { get { return Failed + Skipped; } }
    }

    public static class SegmentPatcher
    {
        // 引擎实测目录结构：<tmpDir>\<name>\0____\<index>.<ext>
        //   0____ 的后缀是 4 个下划线（流序号 + 分隔符），不同版本可能换成别的数字
        private const string StreamSuffix = "____";

        // 引擎落盘的临时文件后缀：<idx>.<ext>.tmp。它存在说明这一片下载中断或写盘失败，
        // 是「该片没下完」的铁证——比长度、比文件名都硬。
        private const string TmpSuffix = ".tmp";

        // 补片上限只看「已落盘残片率」：坏片（文件在、内容解不开）占比不超过该比例才补，
        // 不设绝对片数硬上限（1000 片允许补到 500 片）。残片靠邻片顶替会把成片补成同一片
        // 反复重复，内容严重失真、比老实报错更坑，所以残片过多才整组放弃。
        // 注意「未下载」分片不计入残片率：那是干净的空位，顶替补齐后至少能出片，后续续传
        // 还能换回真片；若把未下载分片也算进分母/分子，一次大缺口就会把补片整条路堵死
        // （实测缺 412/517 = 79.7% 直接放弃，判坏分支与 .bad 留证永远执行不到）。
        // 默认 30%（原 50 太宽）：顶替出来的片在成片里就是同一画面反复，比例越高成片越失真；
        // 高级设置「补片上限」（配置键 patchPercent）可按 1–70 调整，经 maxPercent 传入。
        public const int MaxPatchPercent = AppConfig.PatchPercentDefault;

        // 判定「这条流确实被 AES 加密过」的门槛：样本至少这么多片，且其中长度能被 16 整除的
        // 占到 90% 以上。AES-128-CBC 是 16 字节分组加密，加密后的分片长度必然是 16 的整数倍，
        // 所以正常加密流几乎 100% 对齐；非加密流的长度分布没有这个规律（对齐率约 1/16），
        // 达不到门槛就一律不按长度判坏，宁可漏补也不能把正常分片全判成坏片。
        private const int AesAlignSampleMin = 8;
        private const int AesAlignPercent = 90;

        // 补片模式 PatchMode 已提升为 Rem.Services 命名空间级 enum（定义在 PatchPlan.cs，
        // 与 PatchStage / PatchVerdict 并列）；此处不再保留嵌套定义，同命名空间引用无需额外 using。

        /// <summary>隔离留证后缀：Isolate 阶段把坏片改成 &lt;idx&gt;.ext.bad，任务收尾由 ClearBadFiles 统一清掉，不留孤儿。</summary>
        public const string BadSuffix = ".bad";

        // 第 9 项：收尾清理 .bad 时日志里只列前 N 个文件名，避免一次清理几百片把日志刷爆。
        private const int ClearListMax = 20;

        /// <summary>
        /// 扫描 tmpDir 下已下载的分片，把缺失索引用相邻分片复制顶替（有损，只应作为 ①② 阶段用尽后的最后手段）。
        /// </summary>
        /// <param name="tmpDir">引擎的 --tmp-dir 值（形如 &lt;保存目录&gt;\.parts\&lt;名字&gt;）</param>
        /// <param name="apply">false 时只统计不改盘（供测试与预演使用）</param>
        /// <param name="log">可空</param>
        /// <param name="maxPercent">残片率上限（%）：只看已落盘残损分片的占比，超过就不再补残片；未下载分片不受此限；默认 MaxPatchPercent，可由配置调整</param>
        public static PatchReport Patch(string tmpDir, bool apply, Logger log, int maxPercent = MaxPatchPercent)
        {
            return Scan(tmpDir, apply, log, maxPercent, PatchMode.Replace);
        }

        /// <summary>
        /// 隔离模式（补片第 2 阶段）：不碰相邻分片，只把「已落盘但残损」的坏片与残留 .tmp 移走，
        /// 让下一轮整轮续跑把这些索引当缺片重新下载。无损修复，优先级必须高于相邻顶替。
        /// </summary>
        public static PatchReport Isolate(string tmpDir, bool apply, Logger log)
        {
            return Scan(tmpDir, apply, log, MaxPatchPercent, PatchMode.Isolate);
        }

        private static PatchReport Scan(string tmpDir, bool apply, Logger log, int maxPercent, PatchMode mode)
        {
            PatchReport report = new PatchReport();
            if (string.IsNullOrEmpty(tmpDir) || !Directory.Exists(tmpDir))
            {
                report.Summary = "分片目录不存在：" + (tmpDir == null ? "" : tmpDir);
                return report;
            }

            string partsRoot = FindPartsRoot(tmpDir);
            if (partsRoot.Length == 0)
            {
                report.Summary = "未找到分片目录";
                return report;
            }

            int expected = ExpectedCount(partsRoot);
            List<string> dirs = FindStreamDirs(partsRoot);
            if (dirs.Count == 0)
            {
                report.Summary = "未发现流分片目录（可能分片已被清理）";
                return report;
            }

            for (int i = 0; i < dirs.Count; i++)
            {
                PatchOneDir(dirs[i], expected, apply, report, log, maxPercent, mode);
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("分片 ").Append(report.Total).Append(" 个，缺失 ").Append(report.Missing);
            sb.Append("（未下载 ").Append(report.Absent).Append("，已落盘残损 ").Append(report.Bad).Append("）");
            if (report.Patched > 0) sb.Append("，已顶替 ").Append(report.Patched).Append(" 片");
            if (report.Isolated > 0) sb.Append("，已隔离待重下 ").Append(report.Isolated).Append(" 片");
            if (report.Failed > 0) sb.Append("，无法补 ").Append(report.Failed);
            if (report.Skipped > 0) sb.Append("，残片过多放弃 ").Append(report.Skipped);
            if (report.Lossy) sb.Append("（有损：仍缺 ").Append(report.Remain).Append(" 片）");
            report.Summary = sb.ToString();
            return report;
        }

        /// <summary>
        /// 任务收尾清理：把分片目录里残留的 *.bad 全部删掉（成功、失败路径都要调），
        /// 留证只保留日志文本里的数量与名单，避免 .bad 在 &lt;保存目录&gt;\.parts 下越积越多。
        /// 返回清掉的文件数；出错只记日志不抛。
        /// </summary>
        public static int ClearBadFiles(string tmpDir, Logger log)
        {
            if (string.IsNullOrEmpty(tmpDir) || !Directory.Exists(tmpDir)) return 0;
            string partsRoot = FindPartsRoot(tmpDir);
            if (partsRoot.Length == 0) return 0;
            int removed = 0;
            List<string> gone = new List<string>();
            List<string> dirs;
            try { dirs = FindStreamDirs(partsRoot); }
            catch (Exception __ex) { Note.Swallow(__ex); return 0; }
            for (int i = 0; i < dirs.Count; i++)
            {
                string[] files;
                try { files = Directory.GetFiles(dirs[i], "*" + BadSuffix); }
                catch (Exception __ex) { Note.Swallow(__ex); continue; }
                for (int k = 0; k < files.Length; k++)
                {
                    try
                    {
                        File.Delete(files[k]);
                        removed++;
                        if (gone.Count < ClearListMax) gone.Add(Path.GetFileName(files[k]));
                    }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                }
            }
            if (removed > 0 && log != null)
            {
                // 第 9 项：留证只落在日志里——数量 + 名单（名单超过上限只列前 N 个，避免刷屏）
                string list = gone.Count == 0 ? "" : "：" + string.Join("、", gone.ToArray());
                string more = removed > gone.Count ? "（仅列前 " + gone.Count + " 个）" : "";
                log.Info(">> 清理隔离留证文件 " + removed.ToString() + " 个（*.bad）" + more + list);
            }
            return removed;
        }

        /// <summary>定位「分片根目录」：即包含 &lt;流&gt;____ 子目录的那一层（实测是 &lt;tmp&gt;\&lt;name&gt;）。</summary>
        public static string FindPartsRoot(string tmpDir)
        {
            if (HasStreamDir(tmpDir)) return tmpDir;
            string[] subs;
            try { subs = Directory.GetDirectories(tmpDir); }
            catch (Exception __ex) { Note.Swallow(__ex); return ""; }
            for (int i = 0; i < subs.Length; i++)
            {
                if (HasStreamDir(subs[i])) return subs[i];
            }
            // 兜底：没有 ____ 结构时假定分片直接落在 tmpDir 下，交由后续扫描判断
            return tmpDir;
        }

        private static bool HasStreamDir(string dir)
        {
            try
            {
                string[] subs = Directory.GetDirectories(dir);
                for (int i = 0; i < subs.Length; i++)
                {
                    if (subs[i].EndsWith(StreamSuffix, StringComparison.Ordinal)) return true;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return false;
        }

        /// <summary>列出真正的分片目录（含索引命名文件的目录）。</summary>
        public static List<string> FindStreamDirs(string partsRoot)
        {
            List<string> list = new List<string>();
            try
            {
                string[] subs = Directory.GetDirectories(partsRoot);
                for (int i = 0; i < subs.Length; i++)
                {
                    if (subs[i].EndsWith(StreamSuffix, StringComparison.Ordinal)) list.Add(subs[i]);
                }
                if (list.Count == 0)
                {
                    // 再下一层：兼容「<tmp>\<name>\<更高层级>\0____」这类嵌套
                    for (int i = 0; i < subs.Length; i++)
                    {
                        string[] grand;
                        try { grand = Directory.GetDirectories(subs[i]); }
                        catch (Exception __ex) { Note.Swallow(__ex); continue; }
                        for (int k = 0; k < grand.Length; k++)
                        {
                            if (grand[k].EndsWith(StreamSuffix, StringComparison.Ordinal)) list.Add(grand[k]);
                        }
                    }
                }
                if (list.Count == 0 && HasIndexedFiles(partsRoot)) list.Add(partsRoot);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return list;
        }

        private static bool HasIndexedFiles(string dir)
        {
            try
            {
                string[] files = Directory.GetFiles(dir);
                for (int i = 0; i < files.Length; i++)
                {
                    int idx;
                    string ext;
                    if (ParseIndex(Path.GetFileName(files[i]), out idx, out ext)) return true;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return false;
        }

        /// <summary>从引擎写出的 m3u8 里数出预期分片数（取各清单最大值）；读不到返回 0。</summary>
        public static int ExpectedCount(string partsRoot)
        {
            int best = 0;
            try
            {
                string[] m3u8 = Directory.GetFiles(partsRoot, "*.m3u8", SearchOption.AllDirectories);
                for (int i = 0; i < m3u8.Length; i++)
                {
                    string body;
                    try { body = File.ReadAllText(m3u8[i], Encoding.UTF8); }
                    catch (Exception __ex) { Note.Swallow(__ex); continue; }
                    int n = 0;
                    string[] lines = body.Replace("\r\n", "\n").Split('\n');
                    for (int k = 0; k < lines.Length; k++)
                    {
                        if (lines[k].TrimStart().StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase)) n++;
                    }
                    if (n > best) best = n;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return best;
        }

        /// <summary>文件名 → 分片索引 + 扩展名；不是「纯数字.扩展名」就返回 false。</summary>
        public static bool ParseIndex(string fileName, out int index, out string ext)
        {
            index = -1;
            ext = "";
            if (string.IsNullOrEmpty(fileName)) return false;
            int dot = fileName.LastIndexOf('.');
            if (dot <= 0 || dot >= fileName.Length - 1) return false;
            string num = fileName.Substring(0, dot);
            ext = fileName.Substring(dot);          // 带点，如 ".ts"
            for (int i = 0; i < num.Length; i++)
            {
                if (num[i] < '0' || num[i] > '9') return false;
            }
            int v;
            if (!int.TryParse(num, out v)) return false;
            if (v < 0) return false;
            index = v;
            return true;
        }

        /// <summary>
        /// 文件名 → 索引 + 命名宽度（数字位数，含前导零）+ 扩展名。
        /// 宽度必须单独保留：引擎只认规范宽度（037.ts），37.ts 在它眼里等于不存在，
        /// 补片若照着 37.ts 的宽度去补，就会「缺 0 / 已补 0」原地死循环。
        /// </summary>
        private static bool ParsePart(string fileName, out int index, out int width, out string ext)
        {
            index = -1;
            width = 0;
            ext = "";
            if (!ParseIndex(fileName, out index, out ext)) return false;
            width = fileName.Substring(0, fileName.LastIndexOf('.')).Length;
            return true;
        }

        /// <summary>文件名形如 &lt;数字&gt;.&lt;扩展名&gt;.tmp（如 037.ts.tmp）时取出索引与扩展名。</summary>
        public static bool ParseTmpIndex(string fileName, out int index, out string ext)
        {
            index = -1;
            ext = "";
            if (string.IsNullOrEmpty(fileName)) return false;
            if (!fileName.EndsWith(TmpSuffix, StringComparison.OrdinalIgnoreCase)) return false;
            string baseName = fileName.Substring(0, fileName.Length - TmpSuffix.Length);
            return ParseIndex(baseName, out index, out ext);
        }

        /// <summary>盘上一个「索引命名分片」的三要素：索引、命名宽度、完整路径。</summary>
        private sealed class PartFile
        {
            public int Index;
            public int Width;
            public string Path;
        }

        /// <summary>同一扩展名下的分片集合：同一索引允许存在多个宽度版本，另记 .tmp 残留索引。</summary>
        private sealed class ExtParts
        {
            public Dictionary<int, List<PartFile>> ByIndex = new Dictionary<int, List<PartFile>>();
            public Dictionary<int, int> WidthCounts = new Dictionary<int, int>();
            public Dictionary<int, string> BadTmp = new Dictionary<int, string>();
            public int NormWidth = 1;
        }

        private static void PatchOneDir(string dir, int expected, bool apply, PatchReport report, Logger log, int maxPercent, PatchMode mode)
        {
            Dictionary<string, ExtParts> byExt = new Dictionary<string, ExtParts>();
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch (Exception __ex) { Note.Swallow(__ex); return; }

            // 第一步：把扩展名、索引、命名宽度、路径四种信息全都留住。
            // 老实现用 SortedDictionary<int, string>，同索引两个宽度时后扫到的直接覆盖前一个，
            // 规范文件被 37.ts 这种脏命名顶掉是必然的。
            for (int i = 0; i < files.Length; i++)
            {
                string name = Path.GetFileName(files[i]);
                int tmpIdx;
                string tmpExt;
                if (ParseTmpIndex(name, out tmpIdx, out tmpExt))
                {
                    ExtParts tmpSet;
                    if (!byExt.TryGetValue(tmpExt, out tmpSet))
                    {
                        tmpSet = new ExtParts();
                        byExt[tmpExt] = tmpSet;
                    }
                    tmpSet.BadTmp[tmpIdx] = files[i];
                    continue;
                }

                int idx;
                int width;
                string ext;
                if (!ParsePart(name, out idx, out width, out ext)) continue;

                ExtParts set;
                if (!byExt.TryGetValue(ext, out set))
                {
                    set = new ExtParts();
                    byExt[ext] = set;
                }
                PartFile pf = new PartFile();
                pf.Index = idx;
                pf.Width = width;
                pf.Path = files[i];
                List<PartFile> sameIdx;
                if (!set.ByIndex.TryGetValue(idx, out sameIdx))
                {
                    sameIdx = new List<PartFile>();
                    set.ByIndex[idx] = sameIdx;
                }
                sameIdx.Add(pf);
                int seen;
                set.WidthCounts.TryGetValue(width, out seen);
                set.WidthCounts[width] = seen + 1;
            }

            // 第二步：规范宽度取「出现次数最多的宽度」（并列取较大者）。
            // 取最大宽度是错的：目录里混进一个 1000.ts 就会把整组补成 0001.ts 这种错命名。
            foreach (KeyValuePair<string, ExtParts> kvWidth in byExt)
            {
                ExtParts wset = kvWidth.Value;
                int bestWidth = 1;
                int bestCount = -1;
                foreach (KeyValuePair<int, int> wc in wset.WidthCounts)
                {
                    if (wc.Value > bestCount || (wc.Value == bestCount && wc.Key > bestWidth))
                    {
                        bestCount = wc.Value;
                        bestWidth = wc.Key;
                    }
                }
                if (wset.WidthCounts.Count > 0) wset.NormWidth = bestWidth;
            }

            int extCount = 0;
            foreach (KeyValuePair<string, ExtParts> kvCount in byExt)
            {
                if (kvCount.Value.ByIndex.Count > 0) extCount++;
            }

            foreach (KeyValuePair<string, ExtParts> kv in byExt)
            {
                ExtParts set = kv.Value;
                // 只有 .tmp 残留、没有任何正式分片的扩展名：不参与统计，避免凭空造出一整串索引
                if (set.ByIndex.Count == 0) continue;
                string ext = kv.Key;
                int normWidth = set.NormWidth;

                SortedDictionary<int, string> map = new SortedDictionary<int, string>();
                int maxIdx = -1;
                foreach (KeyValuePair<int, List<PartFile>> ix in set.ByIndex)
                {
                    if (ix.Key > maxIdx) maxIdx = ix.Key;
                    List<PartFile> versions = ix.Value;

                    // 同索引多宽度：只认规范宽度那个作为正式分片；其余只提示冗余，绝不删除
                    PartFile canon = null;
                    for (int n = 0; n < versions.Count; n++)
                    {
                        if (versions[n].Width != normWidth) continue;
                        if (canon == null)
                        {
                            canon = versions[n];
                        }
                        else if (log != null)
                        {
                            log.Warn(">> 补片：第 " + ix.Key + " 片存在多个规范宽度文件（"
                                     + Path.GetFileName(canon.Path) + " / " + Path.GetFileName(versions[n].Path)
                                     + "），以先扫到的 " + Path.GetFileName(canon.Path) + " 为准");
                        }
                    }

                    if (canon == null)
                    {
                        // 盘上只有非规范宽度文件：引擎根本不认，这些索引等于没下载
                        PartFile stray = versions[0];
                        if (log != null)
                        {
                            log.Warn(">> 补片：第 " + ix.Key + " 片命名宽度不符（" + Path.GetFileName(stray.Path)
                                     + " / 应为 " + Pad(ix.Key, normWidth) + ext + "），按缺失处理");
                        }
                        continue;
                    }

                    map[ix.Key] = canon.Path;
                    for (int n = 0; n < versions.Count; n++)
                    {
                        if (ReferenceEquals(versions[n], canon)) continue;
                        if (log != null)
                        {
                            log.Warn(">> 补片：第 " + ix.Key + " 片规范文件已是 " + Path.GetFileName(canon.Path)
                                     + "，" + Path.GetFileName(versions[n].Path) + " 属冗余旧命名，仅提示不删除");
                        }
                    }
                }

                int total = maxIdx + 1;
                // 清单数的是「整条流」的分片数。同一目录里同时有视频与音频分片时两者数量本来就不同
                // （音频常更少），套用清单数会凭空造出一长串假片，所以只在单一扩展名时才补尾部缺口
                if (extCount == 1 && expected > total) total = expected;

                // 仅当这条流确实是 AES 加密时才敢用长度判坏：加密分片长度必为 16 的整数倍，
                // 对不齐 16 的就是源站尾部写截断的残片（解密必抛 CryptographicException）。
                // 这类残片文件名合法、在盘上「存在」，老逻辑只看文件名永远算 Present，补片根本碰不到它
                bool aesStream = LooksAesEncrypted(map);
                List<int> absent = new List<int>();     // 压根没下载：盘上连文件都没有
                List<int> bad = new List<int>();        // 已落盘但残损：文件在、内容解不开
                for (int i = 0; i < total; i++)
                {
                    report.Total++;
                    string partPath;
                    bool onDisk = map.TryGetValue(i, out partPath);
                    string tmpPath;
                    bool hasTmp = set.BadTmp.TryGetValue(i, out tmpPath);

                    // .tmp 是「这片没下完」的铁证：写临时文件说明下载中断或写盘失败。
                    // 此时盘上即使有 <idx>.ts 且长度刚好对得上 16，也一律判坏——半截数据比没有更坑。
                    if (hasTmp)
                    {
                        bad.Add(i);
                        if (log != null)
                        {
                            log.Warn(">> 补片：第 " + i + " 片存在 " + Path.GetFileName(tmpPath)
                                     + "，判定为坏片（下载未完成铁证）");
                        }
                        continue;
                    }
                    if (!onDisk)
                    {
                        absent.Add(i);
                        continue;
                    }
                    if (aesStream && IsBrokenAesPart(partPath))
                    {
                        bad.Add(i);
                        if (log != null)
                        {
                            log.Warn(">> 补片：" + Path.GetFileName(partPath) + " 长度 " + FileLength(partPath)
                                     + " 不是 16 的整数倍，判定为解密不了的坏片");
                        }
                        continue;
                    }
                    report.Present++;
                }
                if (absent.Count == 0 && bad.Count == 0) continue;
                report.Missing += absent.Count + bad.Count;
                report.Absent += absent.Count;
                report.Bad += bad.Count;

                // 闸门只针对「已落盘但残损」的坏片：残片靠邻片顶替只会在成片里反复重复同一画面，
                // 残片占比过高说明源站这批数据本身就烂，补也救不回来，才整组放弃。
                // 「未下载」分片是干净的空位，顶替补齐后至少能出片、后续续传还能换回真片，
                // 所以一律不进闸门——否则一次大缺口就把补片整条路堵死，判坏 → .bad 留证 →
                // 相邻顶替这条分支永远执行不到（实测缺 412/517 时正是这样被整组放弃的）。
                List<int> todo = new List<int>(absent);
                if (bad.Count > 0)
                {
                    if (mode == PatchMode.Isolate)
                    {
                        // 隔离阶段是无损的：残片留在盘上只会让引擎一轮轮判失败，整批挪走等重下，
                        // 因此不受残片率闸门约束（闸门只约束「拿邻片顶替」这种有损动作）。
                        todo.AddRange(bad);
                    }
                    else if (bad.Count * 100 > total * maxPercent)
                    {
                        report.Skipped += bad.Count;
                        if (log != null)
                        {
                            log.Warn(">> 补片：" + Path.GetFileName(dir) + " 的 " + ext + " 已落盘残片 "
                                     + bad.Count + "/" + total + "，超过自动补片上限（残片率 "
                                     + maxPercent + "%），残片不补；未下载的 " + absent.Count
                                     + " 片仍照常顶替补齐");
                        }
                    }
                    else
                    {
                        todo.AddRange(bad);
                    }
                }
                if (todo.Count == 0) continue;
                todo.Sort();

                // ② 隔离模式：只把坏片/残留 .tmp 改成 *.bad 挪开，等整轮续跑重新下载，不做任何顶替
                if (mode == PatchMode.Isolate)
                {
                    for (int m = 0; m < todo.Count; m++)
                    {
                        int bi = todo[m];
                        PatchItem bitem = new PatchItem();
                        bitem.Dir = dir;
                        bitem.Index = bi;
                        string bpath = "";
                        if (!map.TryGetValue(bi, out bpath)) bpath = "";
                        string tpath = "";
                        bool hasTmp = set.BadTmp.TryGetValue(bi, out tpath);

                        if (bpath.Length == 0 && !hasTmp)
                        {
                            bitem.Reason = "盘上已无可隔离的残片";
                            report.Items.Add(bitem);
                            continue;
                        }

                        if (!apply)
                        {
                            bitem.Done = true;
                            bitem.Reason = "预演（未落盘）";
                            report.Isolated++;
                            report.Items.Add(bitem);
                            continue;
                        }

                        try
                        {
                            if (bpath.Length > 0 && File.Exists(bpath))
                            {
                                string to = bpath + BadSuffix;
                                if (File.Exists(to)) File.Delete(to);
                                File.Move(bpath, to);
                                report.Evidence.Add(Path.GetFileName(bpath) + " → " + Path.GetFileName(to));
                            }
                            if (hasTmp && File.Exists(tpath))
                            {
                                // 残留 .tmp 一起隔离：留着它会继续被判定成「有片但没写完」，整轮续跑还是卡在这里
                                string to = tpath + BadSuffix;
                                if (File.Exists(to)) File.Delete(to);
                                File.Move(tpath, to);
                                report.Evidence.Add(Path.GetFileName(tpath) + " → " + Path.GetFileName(to));
                            }
                            bitem.Done = true;
                            bitem.Reason = "已隔离，等整轮重下";
                            report.Isolated++;
                            report.Items.Add(bitem);
                            if (log != null)
                            {
                                log.Warn(">> 补片：第 " + bi + " 片已隔离（" + Path.GetFileName(dir) + "/" + ext
                                         + "），下一轮整轮续跑重新下载");
                            }
                        }
                        catch (Exception ex)
                        {
                            bitem.Reason = "隔离失败：" + ex.Message;
                            report.Failed++;
                            report.Items.Add(bitem);
                            if (log != null) log.Err(">> 隔离失败 第 " + bi + " 片：" + ex.Message);
                        }
                    }
                    continue;
                }

                // 本次已被顶替过的索引：顶替产物绝不能再被当成源，否则一段缺口会被级联复制成同一画面
                List<int> replaced = new List<int>();

                for (int m = 0; m < todo.Count; m++)
                {
                    int i = todo[m];
                    PatchItem item = new PatchItem();
                    item.Dir = dir;
                    item.Index = i;
                    item.TargetName = Pad(i, normWidth) + ext;   // 必须用规范宽度，否则引擎认不出这片

                    // 顶替源必须是完好分片：坏片再拿去顶替只会把残片扩散到更多索引；
                    // 本次已顶替出来的产物同样不能当源，否则一个真片会被复制成整段重复画面。
                    int srcIdx = PickSource(map, i, bad, replaced);
                    if (srcIdx < 0)
                    {
                        item.Reason = "前后都没有可用分片";
                        report.Failed++;
                        report.Items.Add(item);
                        if (log != null) log.Warn(">> 补片：缺第 " + i + " 片，前后均无可用分片，跳过");
                        continue;
                    }

                    item.SourceName = Path.GetFileName(map[srcIdx]);
                    string srcPath = map[srcIdx];
                    string dstPath = Path.Combine(dir, item.TargetName);

                    if (!apply)
                    {
                        item.Reason = "预演（未落盘）";
                        report.Items.Add(item);
                        continue;
                    }

                    try
                    {
                        // 顶替前先把已落盘的坏片改名成 <idx>.ext.bad 留证（第 9 项口径）：
                        // 证据要在本次任务内可查（日志名单 + report.Evidence + .bad 原件），
                        // 但 .bad 只是中间证据，任务收尾由 ClearBadFiles 统一清掉，不在分片目录留孤儿。
                        // 未下载分片（盘上没有文件）没有可改名对象，跳过。
                        string badPath = "";
                        if (bad != null && bad.Contains(i) && map.TryGetValue(i, out badPath)
                            && badPath.Length > 0 && File.Exists(badPath))
                        {
                            string badTo = badPath + BadSuffix;
                            if (File.Exists(badTo)) File.Delete(badTo);
                            File.Move(badPath, badTo);
                            report.Evidence.Add(Path.GetFileName(badPath) + " → " + Path.GetFileName(badTo));
                        }
                        File.Copy(srcPath, dstPath, true);
                        item.Done = true;
                        report.Patched++;
                        replaced.Add(i);
                        report.Evidence.Add(item.TargetName + " ← " + item.SourceName);
                        report.Items.Add(item);
                        if (log != null)
                        {
                            log.Warn(">> 补片：" + item.TargetName + " ← " + item.SourceName
                                     + "（第 " + i + " 片不可用，用相邻分片顶替，画面该处会重复）");
                        }
                    }
                    catch (Exception ex)
                    {
                        item.Reason = "复制失败：" + ex.Message;
                        report.Failed++;
                        report.Items.Add(item);
                        if (log != null) log.Err(">> 补片失败 " + item.TargetName + "：" + ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// 这条流是不是真被 AES 加密过。AES-128-CBC 的密文长度必然是 16 的整数倍，所以
        /// 「绝大多数分片长度都能被 16 整除」本身就是加密过的证据；样本不足或对齐率不达标
        /// 一律判为未加密——非加密流绝不允许按长度判坏，否则正常分片会被整批误判。
        /// </summary>
        public static bool LooksAesEncrypted(SortedDictionary<int, string> map)
        {
            if (map == null || map.Count < AesAlignSampleMin) return false;
            int sampled = 0;
            int aligned = 0;
            foreach (string p in map.Values)
            {
                long len = FileLength(p);
                if (len <= 0) continue;
                sampled++;
                if (len % 16 == 0) aligned++;
            }
            if (sampled < AesAlignSampleMin) return false;
            return aligned * 100 >= sampled * AesAlignPercent;
        }

        /// <summary>
        /// 加密流里长度对不上 16 的分片一定解不开，属于「残缺但存在」的坏片；
        /// 0 字节文件同样是无内容的空壳，一并判坏。读长度失败按「未知」处理，不误判。
        /// </summary>
        public static bool IsBrokenAesPart(string path)
        {
            long len = FileLength(path);
            if (len < 0) return false;
            if (len == 0) return true;
            return len % 16 != 0;
        }

        /// <summary>取分片字节数；读不到返回 -1（按「未知」处理，不判好也不判坏）。</summary>
        private static long FileLength(string path)
        {
            if (string.IsNullOrEmpty(path)) return -1;
            try { return new FileInfo(path).Length; }
            catch (Exception __ex) { Note.Swallow(__ex); return -1; }
        }

        /// <summary>
        /// 挑一个完好的相邻分片顶替第 i 片：先向前找最近的、再向后找最近的，跳过已判定为坏片的索引。
        /// 不能只看 ±1：整段连续缺口时 ±1 常常也不在盘上，只看一圈会白浪费一次补片机会。
        /// 优先向前：补片循环按索引升序推进，前一枚往往刚被补上，正好形成链式沿用同一画面，
        /// 视觉上比跳动到后方更连贯。
        /// 但「本次已顶替出来的产物」必须排除（replaced）：否则一段缺口会被逐个喂给同一个产物，
        /// 一个真片被级联复制成整段同一画面，污染面远超原始缺口。
        /// </summary>
        /// <remarks>internal 而非 private：顶替源去污染（同一目标片最多顶替一次、产物不得再当源）
        /// 是本轮修的核心不变量，必须能被 tests\CoreTests.cs 直接断言，否则下次重构又会悄悄退化。</remarks>
        internal static int PickSource(SortedDictionary<int, string> map, int i, List<int> bad, List<int> replaced)
        {
            int front = -1;
            foreach (int k in map.Keys)
            {
                if (k >= i || bad.Contains(k) || (replaced != null && replaced.Contains(k))) continue;
                front = k;
            }
            if (front >= 0) return front;

            foreach (int k in map.Keys)
            {
                if (k <= i || bad.Contains(k) || (replaced != null && replaced.Contains(k))) continue;
                return k;
            }
            return -1;
        }

        /// <summary>按该扩展名的规范宽度补零（宽度 1 时原样输出，如引擎的 "0.ts" 命名）。</summary>
        private static string Pad(int index, int width)
        {
            string s = index.ToString();
            while (s.Length < width) s = "0" + s;
            return s;
        }
    }
}
