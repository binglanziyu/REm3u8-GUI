using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Rem.Core;
using Rem.Services;

namespace Rem.UI
{
    /// <summary>
    /// 失败原因的「详细报错」采集：引擎控制台输出里挑出 WARN / ERROR / 中文错误行，
    /// 挑不到就退回最后几十行原始输出，保证任务失败后详情面板一定看得到东西。
    /// </summary>
    public sealed partial class MainForm
    {
        private static bool IsErrLine(string l)
        {
            if (string.IsNullOrEmpty(l)) return false;
            if (l.IndexOf("WARN", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (l.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (l.IndexOf("FATAL", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (l.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (l.IndexOf("失败", StringComparison.Ordinal) >= 0) return true;
            if (l.IndexOf("错误", StringComparison.Ordinal) >= 0) return true;
            if (l.IndexOf("异常", StringComparison.Ordinal) >= 0) return true;
            if (l.IndexOf("超时", StringComparison.Ordinal) >= 0) return true;
            if (l.IndexOf("无法", StringComparison.Ordinal) >= 0) return true;
            if (l.IndexOf("拒绝", StringComparison.Ordinal) >= 0) return true;
            if (l.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>
        /// 从引擎日志（re_*.log）末尾挑错误行，最多 maxLines 行。
        /// 一条错误行都没有时退回日志最后几行——总比空着强。
        /// </summary>
        private static string ReadErrTail(string path, int maxLines)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string[] all;
            try
            {
                if (!File.Exists(path)) return "";
                all = File.ReadAllLines(path);
            }
            catch (Exception ex) { Note.Swallow(ex); return ""; }
            if (all == null || all.Length == 0) return "";

            List<string> errs = new List<string>();
            List<string> tail = new List<string>();
            int from = Math.Max(0, all.Length - 800);
            for (int i = from; i < all.Length; i++)
            {
                string l = (all[i] ?? "").Trim();
                if (l.Length == 0) continue;
                if (tail.Count >= 60) tail.RemoveAt(0);
                tail.Add(l);
                if (IsErrLine(l))
                {
                    if (errs.Count >= 60) errs.RemoveAt(0);
                    errs.Add(l);
                }
            }

            List<string> pick = errs.Count > 0 ? errs : tail;
            if (pick.Count == 0) return "";
            int start = Math.Max(0, pick.Count - Math.Max(1, maxLines));
            StringBuilder sb = new StringBuilder();
            for (int i = start; i < pick.Count; i++)
            {
                if (sb.Length > 0) sb.Append("\r\n");
                sb.Append(pick[i]);
            }
            return sb.ToString();
        }

        /// <summary>把两段报错拼起来，空段自动跳过</summary>
        private static string MergeDetail(string a, string b)
        {
            bool ha = !string.IsNullOrEmpty(a);
            bool hb = !string.IsNullOrEmpty(b);
            if (ha && hb) return a + "\r\n" + b;
            if (ha) return a;
            return hb ? b : "";
        }
    }
}
