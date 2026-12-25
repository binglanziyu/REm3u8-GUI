// =====================================================================
//  Core\TmpGuard.cs — 续传临时目录的归属校验（P1-1）
//  背景：*.resume.json 里记录的 tmp 是纯文本，任何能改文件的人都能把它写成
//  "D:\" 或 "C:\Users"，而续传成功后 PruneParts() 会对它做 Directory.Delete(x, true)。
//  这里给出唯一判定口径：只有落在「本项目为该任务预分配的 .parts\<名字>」之下的路径
//  才允许作为 --tmp-dir 使用、才允许被递归清理，其余一律忽略并重建。
//  新口径（P0-1）分片目录带任务 Id 后缀：.parts\<名字>.<id8>，判定口径同步认这一形态。
// =====================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Rem.Core
{
    public static class TmpGuard
    {
        /// <summary>
        /// 归一化路径用于比较：绝对化 + 去掉尾部目录分隔符 + 统一分隔符。
        /// 不解析符号链接（Windows 上不做 reparse point 展开），只做字面归一。
        /// </summary>
        public static string Norm(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Trim();
            if (p.Length == 0) return "";
            try { p = Path.GetFullPath(p); }
            catch (Exception __ex) { Note.Swallow(__ex); return ""; }
            p = p.TrimEnd('\\', '/');
            // 根目录（"D:" / "D:\"）TrimEnd 后只剩盘符，补回分隔符以免误判为普通目录
            if (p.Length == 2 && p[1] == ':') p += "\\";
            return p;
        }

        /// <summary>本项目为某任务预分配的临时分片目录：&lt;saveDir&gt;\.parts\&lt;name&gt;。</summary>
        public static string Expected(string saveDir, string name)
        {
            if (string.IsNullOrEmpty(saveDir) || string.IsNullOrEmpty(name)) return "";
            string root = saveDir.Trim();
            if (root.Length == 0) return "";
            string p;
            try { p = Path.Combine(root, ".parts", name); }
            catch (Exception __ex) { Note.Swallow(__ex); return ""; }
            return Norm(p);
        }

        /// <summary>
        /// tmp 是否归属于当前任务：必须与预期路径完全一致，或位于其下（子目录）。
        /// 返回 false 时调用方必须忽略该 tmp（当作新任务重新生成），且绝不可对其做递归删除。
        /// </summary>
        public static bool Owned(string saveDir, string name, string tmp)
        {
            string want = Expected(saveDir, name);
            string got = Norm(tmp);
            if (want.Length == 0 || got.Length == 0) return false;
            if (string.Equals(want, got, StringComparison.OrdinalIgnoreCase)) return true;
            // 必须是 want + 分隔符 的前缀，避免 "name2" 命中 "name" 这类同前缀误判
            if (got.StartsWith(want + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            // 新口径（P0-1）：同名分片目录带任务 Id 后缀 —— .parts\<名字>.<id8>，续传文件里写的就是它。
            // 只认紧跟在 <名字>. 之后的 8 位十六进制这一段（其下的分片子目录同样认父级那一段），
            // 不接受别的名字：.parts\demo2 与 .parts\其它任务 一律不算本任务。
            string head = want + ".";
            if (!got.StartsWith(head, StringComparison.OrdinalIgnoreCase)) return false;
            string rest = got.Substring(head.Length);
            int sep = rest.IndexOf('\\');
            if (sep >= 0) rest = rest.Substring(0, sep);
            return IsHex8(rest);
        }

        /// <summary>是否为 8 位十六进制串（分片目录里的任务 Id 片段）。</summary>
        private static bool IsHex8(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 8) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                bool ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>
        /// 任务 Id 后缀（P0-1 根治）：把 8 位 Id 过滤成安全的目录名片段。
        /// 只保留 0-9a-f，长度截到 8；非法或空 Id 返回空串，表示沿用旧口径（不带后缀）。
        /// 这样即便 jobs.json 被手工改成含路径分隔符的 Id，也不会把临时目录指到别处。
        /// </summary>
        public static string SafeId(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return "";
            string s = taskId.Trim().ToLowerInvariant();
            StringBuilder sb = new StringBuilder(8);
            for (int i = 0; i < s.Length && sb.Length < 8; i++)
            {
                char ch = s[i];
                bool ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
                if (ok) sb.Append(ch);
            }
            return sb.Length == 0 ? "" : sb.ToString();
        }

        /// <summary>
        /// 带任务 Id 的分片目录名：&lt;name&gt;.&lt;id8&gt;；Id 不可用时退回 &lt;name&gt;（兼容旧数据）。
        /// </summary>
        public static string NameWithId(string name, string taskId)
        {
            if (string.IsNullOrEmpty(name)) return name;
            string id = SafeId(taskId);
            if (id.Length == 0) return name;
            return name + "." + id;
        }

        /// <summary>带任务 Id 的预分配临时目录：&lt;saveDir&gt;\.parts\&lt;name&gt;.&lt;id8&gt;。</summary>
        public static string Expected(string saveDir, string name, string taskId)
        {
            return Expected(saveDir, NameWithId(name, taskId));
        }

        /// <summary>
        /// 从分片目录路径里反解出它自带的 8 位任务 Id（P0-1 根治的配套能力）。
        /// 只认 &lt;saveDir&gt;\.parts\&lt;名字&gt;.&lt;hex8&gt; 这一种形态（其下的子目录同样认父级那一段），
        /// 解不出来返回空串。用途：拖入旧 resume 文件时程序手上没有任务 Id，
        /// 靠它沿用分片目录原本的身份，而不是换一个新 Id 把已有进度判成「不属于本任务」丢掉。
        /// </summary>
        public static string EmbeddedId(string saveDir, string name, string tmp)
        {
            string want = Expected(saveDir, name);
            string got = Norm(tmp);
            if (want.Length == 0 || got.Length == 0) return "";
            string head = want + ".";
            if (!got.StartsWith(head, StringComparison.OrdinalIgnoreCase)) return "";
            string rest = got.Substring(head.Length);
            int sep = rest.IndexOf('\\');
            if (sep >= 0) rest = rest.Substring(0, sep);
            if (!IsHex8(rest)) return "";
            return rest.ToLowerInvariant();
        }

        /// <summary>
        /// 按「名字 + 任务 Id」校验归属，并兼容旧版 resume：
        /// 先按新口径（带 Id 后缀）判定，不成立再按旧口径（无后缀，v3.1.3 及更早）判定。
        /// 两个口径都要求落在本任务的 .parts 之下，因此不会放宽到无关目录；
        /// 同名并发冲突由起跑前的 OutputBusy 抢占挡住，不存在两条任务共用同一旧目录的情形。
        /// </summary>
        public static bool Owned(string saveDir, string name, string taskId, string tmp)
        {
            string withId = NameWithId(name, taskId);
            if (Owned(saveDir, withId, tmp)) return true;
            if (withId == name) return false;
            return Owned(saveDir, name, tmp);
        }

        /// <summary>
        /// 清掉保存目录里「本任务名」的续传文件残留：&lt;名字&gt;.resume.json（旧口径）
        /// 与 &lt;名字&gt;.&lt;id8&gt;.resume.json（新口径）。返回被删掉的路径。
        /// RemoveResume() 只删「本次运行写成的那一份」：暂停/取消/换 Id 重开留下的同名续传文件
        /// 会一直躺在保存目录里，表现为「已经下载完了，窗口还提示有未完成任务、拖进去又要续传」。
        /// 只按任务名精确匹配（含 8 位十六进制中缀），不碰其它任务的续传文件、不碰成品。
        /// </summary>
        public static List<string> PruneResumeFiles(string saveDir, string name)
        {
            List<string> gone = new List<string>();
            if (string.IsNullOrEmpty(saveDir) || string.IsNullOrEmpty(name)) return gone;
            string[] files;
            try
            {
                if (!Directory.Exists(saveDir)) return gone;
                files = Directory.GetFiles(saveDir, "*.resume.json");
            }
            catch (Exception __ex) { Note.Swallow(__ex); return gone; }
            const string tail = ".resume.json";
            string legacy = name + tail;
            string head = name + ".";
            for (int i = 0; i < files.Length; i++)
            {
                string leaf;
                try { leaf = Path.GetFileName(files[i]); }
                catch (Exception __ex2) { Note.Swallow(__ex2); continue; }
                bool mine = string.Equals(leaf, legacy, StringComparison.OrdinalIgnoreCase);
                if (!mine && leaf.Length == head.Length + 8 + tail.Length
                    && leaf.StartsWith(head, StringComparison.OrdinalIgnoreCase)
                    && leaf.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
                {
                    mine = IsHex8(leaf.Substring(head.Length, 8));
                }
                if (!mine) continue;
                Fs.TryDeleteFile(files[i]);
                // 删不掉（被别的实例占用等）就不计入，下次收尾还会再试一遍
                try { if (!File.Exists(files[i])) gone.Add(files[i]); }
                catch (Exception __ex3) { Note.Swallow(__ex3); }
            }
            return gone;
        }
    }
}
