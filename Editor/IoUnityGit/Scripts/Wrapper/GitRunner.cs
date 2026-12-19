using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using IoUnityGit.Logger;

namespace IoUnityGit.Wrapper
{
    /// <summary>一次 git 命令的执行结果。</summary>
    public sealed class GitResult
    {
        /// <summary>进程退出码，超时或启动失败时为 -1</summary>
        public int ExitCode;

        /// <summary>标准输出（UTF-8）</summary>
        public string StdOut = string.Empty;

        /// <summary>标准错误（UTF-8）</summary>
        public string StdErr = string.Empty;

        /// <summary>是否因超时被强制结束</summary>
        public bool TimedOut;

        /// <summary>退出码为 0 即视为成功</summary>
        public bool Success => ExitCode == 0;

        /// <summary>取适合展示给用户的错误文本（优先 stderr）</summary>
        public string ErrorText
        {
            get
            {
                string text = string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdErr;
                return (text ?? string.Empty).Trim();
            }
        }
    }

    /// <summary>
    /// 直接调用系统 <c>git</c> 可执行文件的底层执行器。
    /// 可在后台线程调用，内部不使用任何 Unity API。
    /// </summary>
    public static class GitRunner
    {
        private static readonly object detectLock = new object();
        private static bool detected;
        private static string gitPath;
        private static string gitVersion;

        /// <summary>已检测到的 git 可执行文件路径，未安装时为 null。</summary>
        public static string GitPath
        {
            get
            {
                Detect();
                return gitPath;
            }
        }

        /// <summary>git 版本字符串（如 "git version 2.35.1.windows.2"），未安装时为 null。</summary>
        public static string GitVersion
        {
            get
            {
                Detect();
                return gitVersion;
            }
        }

        /// <summary>当前系统是否能找到可用的 git。</summary>
        public static bool IsGitAvailable()
        {
            return GitPath != null;
        }

        /// <summary>清除 git 检测缓存（例如用户刚安装了 git 后点击重试）。</summary>
        public static void ResetDetection()
        {
            lock (detectLock)
            {
                detected = false;
                gitPath = null;
                gitVersion = null;
            }
        }

        /// <summary>按「PATH → 常见安装位置」的顺序探测可用的 git，并缓存结果。</summary>
        private static void Detect()
        {
            lock (detectLock)
            {
                if (detected) return;
                detected = true;

                var candidates = new List<string> { "git" };

                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    candidates.Add(Path.Combine(programFiles, "Git", "cmd", "git.exe"));
                    candidates.Add(Path.Combine(programFiles, "Git", "bin", "git.exe"));
                    candidates.Add(Path.Combine(localAppData, "Programs", "Git", "cmd", "git.exe"));
                }
                else
                {
                    candidates.Add("/usr/bin/git");
                    candidates.Add("/usr/local/bin/git");
                    candidates.Add("/opt/homebrew/bin/git");
                }

                foreach (string candidate in candidates)
                {
                    // 绝对路径先判断文件是否存在，省得白白启动进程
                    if (Path.IsPathRooted(candidate) && !File.Exists(candidate)) continue;

                    GitResult result = RunInternal(candidate, null, new[] { "--version" }, null, 10000);
                    if (result.Success)
                    {
                        gitPath = candidate;
                        gitVersion = result.StdOut.Trim();
                        GitLogger.Log($"检测到 Git：{gitPath}（{gitVersion}）");
                        return;
                    }
                }

                GitLogger.LogWarning("未检测到 Git，请先安装 Git 并确保其在 PATH 中。");
            }
        }

        /// <summary>在指定目录执行一条 git 命令。</summary>
        /// <param name="workingDirectory">工作目录（通常是仓库根目录）</param>
        /// <param name="args">git 参数列表，每个元素是一个独立参数，内部负责转义</param>
        /// <param name="stdin">需要写入标准输入的文本（UTF-8，无 BOM），不需要时传 null</param>
        /// <param name="timeoutMs">超时毫秒数，超时会强制结束进程</param>
        /// <param name="extraEnv">额外的环境变量（如 GCM_INTERACTIVE），不需要时传 null</param>
        /// <returns>执行结果</returns>
        public static GitResult Run(string workingDirectory, IEnumerable<string> args, string stdin = null,
            int timeoutMs = 120000, IDictionary<string, string> extraEnv = null)
        {
            string git = GitPath;
            if (git == null)
            {
                return new GitResult { ExitCode = -1, StdErr = "未找到 Git，请先安装 Git 并加入 PATH。" };
            }

            return RunInternal(git, workingDirectory, args, stdin, timeoutMs, extraEnv);
        }

        private static GitResult RunInternal(string git, string workingDirectory, IEnumerable<string> args,
            string stdin, int timeoutMs, IDictionary<string, string> extraEnv = null)
        {
            var result = new GitResult();

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = git,
                    Arguments = BuildArguments(args),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = stdin != null,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false)
                };

                if (!string.IsNullOrEmpty(workingDirectory))
                {
                    startInfo.WorkingDirectory = workingDirectory;
                }

                // 禁止 git 在终端里等待输入用户名/密码，否则后台进程会一直挂起
                startInfo.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";

                // 固定使用英文消息，代码里会按 "did not match any files" 这类固定文案判断错误类型
                startInfo.EnvironmentVariables["LC_ALL"] = "C";

                if (extraEnv != null)
                {
                    foreach (var pair in extraEnv) startInfo.EnvironmentVariables[pair.Key] = pair.Value;
                }

                using (var process = new Process { StartInfo = startInfo })
                {
                    process.Start();

                    // 必须并行读取两个输出流，否则输出量大时子进程会因管道写满而死锁
                    Task<string> outTask = Task.Run(() => process.StandardOutput.ReadToEnd());
                    Task<string> errTask = Task.Run(() => process.StandardError.ReadToEnd());

                    if (stdin != null)
                    {
                        // 直接写字节，避免 StreamWriter 带出 UTF-8 BOM 污染提交信息
                        byte[] bytes = new UTF8Encoding(false).GetBytes(stdin);
                        process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        process.StandardInput.BaseStream.Flush();
                        process.StandardInput.Close();
                    }

                    if (!process.WaitForExit(timeoutMs))
                    {
                        result.TimedOut = true;
                        try
                        {
                            process.Kill();
                        }
                        catch (InvalidOperationException)
                        {
                            // 进程恰好在此时退出，忽略
                        }

                        process.WaitForExit(2000);
                    }

                    result.StdOut = outTask.Result ?? string.Empty;
                    result.StdErr = errTask.Result ?? string.Empty;
                    result.ExitCode = result.TimedOut ? -1 : process.ExitCode;

                    if (result.TimedOut)
                    {
                        result.StdErr = $"git 命令执行超时（{timeoutMs / 1000} 秒）。" + result.StdErr;
                    }
                }
            }
            catch (Exception ex)
            {
                result.ExitCode = -1;
                result.StdErr = $"无法启动 git：{ex.Message}";
            }

            return result;
        }

        /// <summary>把参数列表拼成 Windows 命令行字符串（遵循 CommandLineToArgvW 的转义规则）。</summary>
        /// <param name="args">参数列表</param>
        /// <returns>可直接赋给 ProcessStartInfo.Arguments 的字符串</returns>
        private static string BuildArguments(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (string arg in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(Quote(arg));
            }

            return sb.ToString();
        }

        private static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    // 引号前的反斜杠要加倍，再额外转义引号本身
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                    sb.Append(c);
                }
            }

            // 结尾的反斜杠会紧贴收尾引号，同样需要加倍
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
