using System;
using System.Text.RegularExpressions;

namespace DeepSeekHarnessTray
{
    /// <summary>
    /// dsh 外部契约：命令拼装与 banner 解析（纯函数）。dsh 变更只改此文件。
    /// 事实来源（2026-08 源码核对）：
    ///   - banner: console.log("dsh web: http://127.0.0.1:<port>" [+ " (LAN: http://...)"]) 走 stdout
    ///   - --host 0.0.0.0 被 dsh 显式拒绝；--port 支持（默认 3080）
    ///   - --version 输出形如 "0.1.0-rc.7"
    /// </summary>
    public static class DshContract
    {
        public const string PackageName = "@deepseek-ai/dsh";
        public const string BannerPrefix = "dsh web: http://";

        /// <summary>锚定前缀，防其他 URL 劫持；LAN 后缀不影响匹配。</summary>
        public static readonly Regex BannerRegex = new Regex(
            @"^dsh web: http://127\.0\.0\.1:(\d+)", RegexOptions.Compiled);

        /// <summary>
        /// 命令统一经 cmd.exe /c 包装：net48 的 Process.Start 无法直接执行 .cmd
        /// （实测 .NET 9 亦然，报"系统找不到指定的文件"）。
        /// </summary>
        public static string BuildCmdLine(string npxCmdPath, int port)
        {
            string inner = Quote(npxCmdPath) + " --yes --prefer-offline " + PackageName +
                " web --host 127.0.0.1 --port " + port.ToString();
            return "/d /s /c \"" + inner + "\"";
        }

        public static string BuildVersionCmdLine(string npxCmdPath)
        {
            string inner = Quote(npxCmdPath) + " --yes --prefer-offline " + PackageName + " --version";
            return "/d /s /c \"" + inner + "\"";
        }

        public static string BuildPreflightCmdLine(string npxCmdPath)
        {
            return "/d /s /c \"" + Quote(npxCmdPath) + " --version\"";
        }

        private static string Quote(string s)
        {
            return "\"" + s + "\"";
        }

        public static bool TryParseBanner(string line, out int port)
        {
            port = 0;
            if (line == null) return false;
            Match m = BannerRegex.Match(line);
            if (!m.Success) return false;
            return int.TryParse(m.Groups[1].Value, out port);
        }

        /// <summary>commander -V 输出，取首个非空行（容忍 "v" 前缀）。</summary>
        public static string ParseVersion(string stdout)
        {
            if (string.IsNullOrWhiteSpace(stdout)) return null;
            string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                char c = line[0];
                if (char.IsDigit(c) || c == 'v') return line;
            }
            return null;
        }
    }
}
