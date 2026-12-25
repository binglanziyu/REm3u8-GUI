// =====================================================================
//  Services\PatchPlan.cs — 补片阶段机与结果判定的唯一真源
//
//  为什么单独抽一个文件：
//   · 第 7 项：原 patchStage 是个 int，既表示"重跑了第几次"又兼职"是否已进入顶替"，
//     两套语义挤在一个变量里，加一个阶段就要改所有比较式。现在它只表达阶段枚举，
//     重跑次数继续由前台的 fgRestartCount / 并行槽的 RestartCount 各自承担。
//   · 第 10 项：前台 FinishPatch 与并行槽 FinishPatchBg 原来各写一套判定
//     （Missing==0 / Missing>0&&Patched==0 / 其余），改一处漏一处。现在两者都只调
//     Judge + Banner，判定与文案不可能再分叉。
//   · 第 3/11 项：部分补齐（顶替上了几片但仍有缺）原来会被写成"分片已补齐"，
//     日志与真实行为不符。四态判定把这条单独拎出来，文案由 Banner 统一生成。
//  纯函数、只用 BCL，UI 与 tests\CoreTests.cs 共用，依赖方向仍是 UI → Services。
// =====================================================================
using System;
using System.Text;

namespace Rem.Services
{
    /// <summary>
    /// 补片阶段（第 7 项）。只表达"走到哪一步"，同类里不带任何计数器：
    /// 重跑了几次由 UI 侧的 fgRestartCount（前台）/ BgSlot.RestartCount（并行槽）单独记账。
    /// </summary>
    public enum PatchStage
    {
        /// <summary>未进入补片。</summary>
        Idle = 0,
        /// <summary>① 整轮续跑重下：保留已下载分片，只补缺的（无损，优先级最高）。</summary>
        Resume = 1,
        /// <summary>② 坏片隔离：残片与残留 .tmp 改名 .bad 后整轮再跑，让引擎重新下载（无损）。</summary>
        Isolate = 2,
        /// <summary>③ 相邻顶替：只有 ①② 都用尽才允许（有损，画面会重复）。</summary>
        Replace = 3,
        /// <summary>三阶段已用尽或已判定补片失败：不再自动补片。</summary>
        Done = 4
    }

    /// <summary>补片结果四态（第 3 项：部分补齐不得记成"已补齐"）。</summary>
    public enum PatchVerdict
    {
        /// <summary>分片本来就齐，压根不用补。</summary>
        Clean = 0,
        /// <summary>顶替上了若干片，缺口全部补上——但画面该处会重复。</summary>
        Patched = 1,
        /// <summary>顶替上了若干片，但仍有补不上/被放弃的缺口——画面重复且不完整。</summary>
        Lossy = 2,
        /// <summary>一片都没救回来。</summary>
        Failed = 3
    }

    /// <summary>
    /// 补片磁盘动作类型（第 7 项阶段契约的一部分，故与 PatchStage / PatchVerdict 并列在 namespace 层，
    /// 不再藏在 SegmentPatcher 里）：Replace = 用相邻分片顶替（有损、画面重复）；
    /// Isolate = 只隔离坏片/残留，等整轮重下（无损）。
    /// </summary>
    public enum PatchMode
    {
        Replace = 0,
        Isolate = 1
    }

    public static class PatchPlan
    {
        /// <summary>
        /// 判定补片结果（单一真源）。顺序即优先级：
        /// 齐了 → Clean；一片没补上 → Failed；补上但有缺 → Lossy；补上且无缺 → Patched。
        /// </summary>
        public static PatchVerdict Judge(PatchReport rep)
        {
            if (rep == null) return PatchVerdict.Failed;
            if (rep.Complete) return PatchVerdict.Clean;
            if (rep.Patched <= 0) return PatchVerdict.Failed;
            if (rep.Failed > 0 || rep.Skipped > 0) return PatchVerdict.Lossy;
            return PatchVerdict.Patched;
        }

        /// <summary>阶段推进的唯一真源：Idle→Resume→Isolate→Replace→Done，Replace 之后不再补片。</summary>
        public static PatchStage Next(PatchStage st)
        {
            switch (st)
            {
                case PatchStage.Idle: return PatchStage.Resume;
                case PatchStage.Resume: return PatchStage.Isolate;
                case PatchStage.Isolate: return PatchStage.Replace;
                default: return PatchStage.Done;
            }
        }

        /// <summary>进入相邻顶替的唯一判据：坏片隔离那一轮确实跑过，才允许顶替。</summary>
        public static bool AllowReplace(PatchStage st)
        {
            return st == PatchStage.Isolate;
        }

        /// <summary>该阶段的磁盘动作类型（只有 Isolate 阶段改名隔离，其余阶段一律顶替/不动）。</summary>
        public static PatchMode WorkOf(PatchStage st)
        {
            return st == PatchStage.Isolate ? PatchMode.Isolate : PatchMode.Replace;
        }

        /// <summary>阶段序号（1/2/3），Done 与 Idle 返回 0。</summary>
        public static int StageNo(PatchStage st)
        {
            switch (st)
            {
                case PatchStage.Resume: return 1;
                case PatchStage.Isolate: return 2;
                case PatchStage.Replace: return 3;
                default: return 0;
            }
        }

        /// <summary>阶段的中文说明——日志里"要做什么"必须与真实动作一致。</summary>
        public static string StageText(PatchStage st)
        {
            switch (st)
            {
                case PatchStage.Resume: return "整轮续跑重下（保留已下载分片，只补缺的）";
                case PatchStage.Isolate: return "坏片隔离后整轮重跑（残片改名 .bad，让引擎重新下载）";
                case PatchStage.Replace: return "相邻分片顶替（有损，画面该处会重复）";
                default: return "不再自动补片";
            }
        }

        /// <summary>
        /// 补片口径说明（第 10 项：前台与并行槽共用同一段文字，避免两处措辞慢慢走偏）。
        /// 未下载是干净空位（顶替补齐还能续传换回真片），残片才是真坏料，两者必须分开交代。
        /// </summary>
        public static string ScopeText(string tag, PatchReport rep)
        {
            if (rep == null) return "";
            string t = string.IsNullOrEmpty(tag) ? ">> 补片口径：" : tag;
            return t + "未下载 " + rep.Absent + " 片（无文件，直接顶替）、已落盘残损 " + rep.Bad
                   + " 片（按 AES 长度/Tail 对齐、.tmp 残留判坏）、残片过多放弃 " + rep.Skipped + " 片";
        }

        /// <summary>
        /// 留证明细（第 9 项）：.bad 不再留在盘上，被顶替/被隔离过哪些片只靠这行日志交代。
        /// max 为 0 或负数表示全量列出。
        /// </summary>
        public static string EvidenceText(PatchReport rep, int max)
        {
            if (rep == null || rep.Evidence == null || rep.Evidence.Count == 0) return "";
            int n = rep.Evidence.Count;
            int m = (max <= 0 || max > n) ? n : max;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < m; i++)
            {
                if (i > 0) sb.Append("；");
                sb.Append(rep.Evidence[i]);
            }
            if (m < n) sb.Append("；…余 ").Append(n - m).Append(" 条");
            return sb.ToString();
        }

        /// <summary>
        /// 补片结论文案（第 3/4/11 项共用）。三种成功形态用词必须互斥：
        /// Clean 说"齐全"、Patched 说"已顶替 N 片"、Lossy 说"已顶替 N 片、仍有 M 片缺失/跳过"，
        /// 任何一条都不许再说"已补齐"。
        /// </summary>
        public static string Banner(string tag, PatchVerdict v, PatchReport rep)
        {
            string t = string.IsNullOrEmpty(tag) ? ">> 补片结果" : tag;
            if (rep == null) return t + "：无结果，无法继续";
            switch (v)
            {
                case PatchVerdict.Clean:
                    return t + "：分片已齐全（无需补片），继续合并（" + rep.Summary + "）";
                case PatchVerdict.Patched:
                    return t + "：已顶替 " + rep.Patched + " 片，缺口全部补上（含 " + rep.Patched
                           + " 片顶替，画面可能重复），继续合并";
                case PatchVerdict.Lossy:
                    return t + "：已顶替 " + rep.Patched + " 片，仍有 " + rep.Remain
                           + " 片缺失/跳过（含 " + rep.Patched + " 片顶替，画面可能重复），成片会缺画面";
                default:
                    return t + "：缺 " + rep.Missing + " 片，一片也未能补上，无法继续（" + rep.Summary + "）";
            }
        }
    }
}
