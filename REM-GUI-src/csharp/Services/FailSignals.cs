// =====================================================================
//  Services\FailSignals.cs — 引擎失败信号的文本判定（纯函数，UI 与断言测试共用）
//  为什么放在 Services 而不是留在 UI 里：这些判定错一次的代价很高——
//  把 token 过期的 403 当成「源站分片残缺」，会白跑一轮自动补片（实测 15 秒）
//  并给用户一个完全错误的结论。放到 Services 才能被 tests\CoreTests.cs 直接断言。
//  依赖方向不变：UI → Services（本文件只用 BCL，不反向依赖 UI）。
//
//  三档判据（3.1 缺陷收紧后）：
//   · Auth    链接鉴权失效 —— 只有 401/403、Unauthorized/Forbidden、token+expired 才算；
//             补片、重下、顶替全都无解，只能换链接。
//   · Part    分片失效（含 404/410、数量校验不通过、混流失败） —— 可重下、可隔离，必要时顶替。
//   · Decrypt 解密失败 —— 分片被截断，可重下。
//  单凭 HttpRequestException / RetryUtil 一律不算鉴权失效：这两组词在任何网络抖动、
//  源站 5xx、超时里都会出现，老实现据此直接中止并宣称「链接已废」，把可重试的错误
//  判成了不可恢复的错误（3.1 缺陷 5）。
// =====================================================================
using System;

namespace Rem.Services
{
    /// <summary>失败类型三档：None 表示这条文本不是失败信号。</summary>
    public enum FailKind
    {
        None = 0,
        Auth = 1,
        Part = 2,
        Decrypt = 3
    }

    public static class FailSignals
    {
        // 401/403 的几种常见写法：引擎自己打的是 "401 (Unauthorized)"，.NET 状态行里
        // 可能是 "HTTP 401" / "status code 401"，两种都认，但绝不能只看状态数字（片号里也有 401）。
        private static readonly string[] AuthStatusWords = new string[]
        {
            "401 (Unauthorized)",
            "403 (Forbidden)",
            "401 Unauthorized",
            "403 Forbidden",
            "HTTP 401",
            "HTTP 403",
            "status code 401",
            "status code 403",
            "StatusCode=401",
            "StatusCode=403"
        };

        // 404/410：分片已经不在源站上（或链接指向的清单过期）。这类错误重下/隔离都可能救回来，
        // 绝对不能算鉴权失效——算错了会直接把一个还能补的任务判死。
        private static readonly string[] PartStatusWords = new string[]
        {
            "404 (Not Found)",
            "410 (Gone)",
            "404 Not Found",
            "410 Gone",
            "HTTP 404",
            "HTTP 410",
            "status code 404",
            "status code 410",
            "StatusCode=404",
            "StatusCode=410"
        };

        /// <summary>
        /// 鉴权/链接失效：只认 401/403、Unauthorized/Forbidden、token+expired 三组证据。
        /// 单凭 HttpRequestException / RetryUtil 不算——那是「重试耗尽」的通用外壳，不代表链接废了。
        /// </summary>
        public static bool LooksLikeAuthFailure(string t)
        {
            if (string.IsNullOrEmpty(t)) return false;
            for (int i = 0; i < AuthStatusWords.Length; i++)
            {
                if (t.IndexOf(AuthStatusWords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            if (t.IndexOf("Unauthorized", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (t.IndexOf("Forbidden", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            // token 过期：必须「token/令牌」与「expired/过期」同时出现才算，单独一个 token 词太泛
            bool token = t.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0
                         || t.IndexOf("令牌", StringComparison.Ordinal) >= 0;
            bool expired = t.IndexOf("expired", StringComparison.OrdinalIgnoreCase) >= 0
                           || t.IndexOf("过期", StringComparison.Ordinal) >= 0;
            return token && expired;
        }

        /// <summary>
        /// 分片失效：数量校验失败 / 混流失败（原三条口径不动）+ 404/410（源站已无此片）。
        /// 这一类是「可重下」的：先整轮续跑，再隔离坏片重跑，最后才谈相邻顶替。
        /// </summary>
        public static bool LooksLikePartFailure(string t)
        {
            if (string.IsNullOrEmpty(t)) return false;
            if (t.IndexOf("分片数量校验不通过", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("Mux failed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (t.IndexOf("ERROR: Failed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            for (int i = 0; i < PartStatusWords.Length; i++)
            {
                if (t.IndexOf(PartStatusWords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// 解密失败特征：源站把分片尾部写截断后，密文长度不再是 16 的整数倍，
        /// AES-128-CBC 解密必然抛 CryptographicException（not a complete block / Padding is invalid）。
        /// 只认这几条专属词：引擎的鉴权失败、重试耗尽同样会顶上 "Unhandled exception"，
        /// 把它当特征词等于把所有失败都算成残片（3.1.1 的误报就是这么来的）。
        /// </summary>
        public static bool LooksLikeDecryptFailure(string t)
        {
            if (string.IsNullOrEmpty(t)) return false;
            if (t.IndexOf("CryptographicException", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (t.IndexOf("not a complete block", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (t.IndexOf("Padding is invalid", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>三档归一的唯一入口：Auth / Part / Decrypt / None。</summary>
        public static FailKind Classify(string t)
        {
            if (string.IsNullOrEmpty(t)) return FailKind.None;
            if (LooksLikeAuthFailure(t)) return FailKind.Auth;
            if (LooksLikeDecryptFailure(t)) return FailKind.Decrypt;
            if (LooksLikePartFailure(t)) return FailKind.Part;
            return FailKind.None;
        }

        /// <summary>
        /// 该行是否算「引擎失败信号」（退出码在这些场景全是 0，只能靠文本）。
        /// 鉴权失效一律排除：它走自己的提示与中止分支，不进补片状态机。
        /// </summary>
        public static bool LooksLikeEngineFailure(string t)
        {
            if (LooksLikeAuthFailure(t)) return false;
            return LooksLikePartFailure(t) || LooksLikeDecryptFailure(t);
        }
    }
}
