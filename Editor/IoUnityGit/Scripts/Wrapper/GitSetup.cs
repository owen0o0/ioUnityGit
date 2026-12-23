using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using IoUnityGit.Constants;
using IoUnityGit.Logger;

namespace IoUnityGit.Wrapper
{
    /// <summary>一次设置类操作的结果。</summary>
    public sealed class SetupResult
    {
        /// <summary>是否成功</summary>
        public bool Success;

        /// <summary>展示给用户的说明（成功提示或失败原因）</summary>
        public string Message;

        /// <summary>构造成功结果。</summary>
        /// <param name="message">成功提示</param>
        public static SetupResult Ok(string message)
        {
            return new SetupResult { Success = true, Message = message };
        }

        /// <summary>构造失败结果。</summary>
        /// <param name="message">失败原因</param>
        public static SetupResult Fail(string message)
        {
            return new SetupResult { Success = false, Message = message };
        }
    }

    /// <summary>git 配置项当前生效值的来源。</summary>
    public enum ConfigSource
    {
        /// <summary>没有设置，提交时 git 会报错</summary>
        NotSet,

        /// <summary>本仓库自定义（仓库级配置）</summary>
        Local,

        /// <summary>自动获取：用户目录下的全局 git 配置</summary>
        Global,

        /// <summary>自动获取：随 git 安装的系统级配置</summary>
        System,

        /// <summary>自动获取：来自环境变量或命令行等其它位置</summary>
        Other
    }

    /// <summary>
    /// 仓库初始化与配置：git init、用户信息、远程地址、访问凭据、连接测试。
    /// 所有方法都只调用系统 git，不使用 Unity API，可以放在后台线程执行。
    /// </summary>
    public static class GitSetup
    {
        /// <summary>Unity 项目常用的 .gitignore 模板（LF 换行）。</summary>
        public const string UnityGitignoreTemplate =
            "# Unity 生成目录\n" +
            "/[Ll]ibrary/\n" +
            "/[Tt]emp/\n" +
            "/[Oo]bj/\n" +
            "/[Bb]uild/\n" +
            "/[Bb]uilds/\n" +
            "/[Ll]ogs/\n" +
            "/[Uu]ser[Ss]ettings/\n" +
            "/[Mm]emoryCaptures/\n" +
            "/[Rr]ecordings/\n" +
            "\n" +
            "# 资源商店工具\n" +
            "/[Aa]ssets/AssetStoreTools*\n" +
            "\n" +
            "# IDE 生成文件\n" +
            ".vs/\n" +
            ".idea/\n" +
            ".consulo/\n" +
            "*.csproj\n" +
            "*.unityproj\n" +
            "*.sln\n" +
            "*.suo\n" +
            "*.tmp\n" +
            "*.user\n" +
            "*.userprefs\n" +
            "*.pidb\n" +
            "*.booproj\n" +
            "*.svd\n" +
            "*.pdb\n" +
            "*.mdb\n" +
            // Unity 会给 Assets 里的 .pdb/.mdb 生成 .meta，源文件已忽略，其 .meta 也要忽略，否则会留下孤儿 .meta
            "*.pidb.meta\n" +
            "*.pdb.meta\n" +
            "*.mdb.meta\n" +
            "*.opendb\n" +
            "*.VC.db\n" +
            "\n" +
            "# 构建产物\n" +
            "*.apk\n" +
            "*.aab\n" +
            "*.unitypackage\n" +
            "*.app\n" +
            // 这些文件被忽略后，Unity 仍会生成 .meta，.meta 也要一起忽略
            "*.apk.meta\n" +
            "*.aab.meta\n" +
            "*.unitypackage.meta\n" +
            "*.app.meta\n" +
            "\n" +
            "# 操作系统生成的文件\n" +
            "Thumbs.db\n" +
            "Desktop.ini\n" +
            ".DS_Store\n" +
            "Thumbs.db.meta\n" +
            "Desktop.ini.meta\n" +
            ".DS_Store.meta\n" +
            "\n" +
            "# 其它\n" +
            "sysinfo.txt\n" +
            "crashlytics-build.properties\n" +
            "\n" +
            "# 自定义：仅忽略项目根目录下的 txt / log / json（前导 / 表示只匹配根目录）\n" +
            // 仅根目录下以 OUT 开头的文件夹（含 OUT 本身）；Windows 上 git 默认不区分大小写，
            // 不加前导 / 的话会误伤 Assets 里的 Outline、Output 等目录
            "/OUT*/\n" +
            "/*.txt\n" +
            "/*.log\n" +
            "/*.json\n";

        /// <summary>.gitattributes 模板：统一 LF 换行，二进制资源不做换行转换（LF 换行）。</summary>
        public const string GitattributesTemplate =
            "# 默认所有文本文件使用 LF 换行符（仓库内与工作区一致）\n" +
            "* text=auto eol=lf\n" +
            "\n" +
            "# Unity YAML 资源：始终按文本处理并使用 LF\n" +
            "*.unity text eol=lf\n" +
            "*.prefab text eol=lf\n" +
            "*.asset text eol=lf\n" +
            "*.meta text eol=lf\n" +
            "*.mat text eol=lf\n" +
            "*.anim text eol=lf\n" +
            "*.controller text eol=lf\n" +
            "\n" +
            "# 二进制文件：不做任何换行转换\n" +
            "*.png binary\n" +
            "*.jpg binary\n" +
            "*.jpeg binary\n" +
            "*.gif binary\n" +
            "*.psd binary\n" +
            "*.tga binary\n" +
            "*.exr binary\n" +
            "*.hdr binary\n" +
            "*.fbx binary\n" +
            "*.blend binary\n" +
            "*.wav binary\n" +
            "*.mp3 binary\n" +
            "*.ogg binary\n" +
            "*.mp4 binary\n" +
            "*.mov binary\n" +
            "*.otf binary\n" +
            "*.ttf binary\n" +
            "*.dll binary\n" +
            "*.so binary\n" +
            "*.a binary\n" +
            "*.aar binary\n" +
            "*.pdf binary\n" +
            "*.zip binary\n";

        /// <summary>.editorconfig 模板：UTF-8、LF 换行、C# 4 空格缩进（LF 换行）。</summary>
        public const string EditorconfigTemplate =
            "root = true\n" +
            "\n" +
            "[*]\n" +
            "charset = utf-8\n" +
            "end_of_line = lf\n" +
            "insert_final_newline = true\n" +
            "trim_trailing_whitespace = false\n" +
            "\n" +
            "[*.cs]\n" +
            "indent_style = space\n" +
            "indent_size = 4\n" +
            "\n" +
            "[*.{md,json,yml,yaml}]\n" +
            "indent_style = space\n" +
            "indent_size = 2\n";

        /// <summary>Unity 项目根目录，初始化时在这里创建 .git。</summary>
        private static string ProjectDir => CLIConstants.ProjectDirectory;

        /// <summary>已有仓库的根目录；没有仓库时退回项目目录。</summary>
        private static string RepoDir => CLIConstants.WorkingDirectory;

        /// <summary>项目是否已经位于一个 git 仓库内。</summary>
        /// <returns>在仓库内返回 true</returns>
        public static bool IsRepository()
        {
            GitResult result = GitRunner.Run(ProjectDir, new[] { "rev-parse", "--is-inside-work-tree" }, null, 15000);
            return result.Success && result.StdOut.Trim() == "true";
        }

        /// <summary>读取当前分支名；空仓库（还没有提交）也能读到。</summary>
        /// <returns>分支名，读取失败返回空字符串</returns>
        public static string GetCurrentBranch()
        {
            GitResult result = GitRunner.Run(RepoDir, new[] { "symbolic-ref", "--short", "HEAD" }, null, 15000);
            return result.Success ? result.StdOut.Trim() : string.Empty;
        }

        /// <summary>
        /// 在 Unity 项目目录初始化一个新仓库。
        /// </summary>
        /// <param name="branch">初始分支名，空则使用 main</param>
        /// <param name="createGitignore">是否生成 Unity 版 .gitignore（已存在时不会覆盖）</param>
        /// <param name="createGitattributes">是否生成 .gitattributes（统一 LF 换行，已存在时不会覆盖）</param>
        /// <param name="createEditorconfig">是否生成 .editorconfig（已存在时不会覆盖）</param>
        /// <returns>操作结果</returns>
        public static SetupResult InitRepository(string branch, bool createGitignore,
            bool createGitattributes = false, bool createEditorconfig = false)
        {
            if (!GitRunner.IsGitAvailable())
            {
                return SetupResult.Fail("未找到 Git，请先安装 Git 并加入 PATH。");
            }

            branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();

            GitBackend.InvalidateRepoCache();
            GitResult check = GitRunner.Run(ProjectDir, new[] { "check-ref-format", "--branch", branch }, null, 15000);
            if (!check.Success)
            {
                return SetupResult.Fail($"分支名「{branch}」不合法。");
            }

            GitResult init = GitRunner.Run(ProjectDir, new[] { "init" }, null, 30000);
            if (!init.Success)
            {
                return SetupResult.Fail("git init 失败：" + init.ErrorText);
            }

            // 不用 git init -b，兼容 2.28 以前的版本；空仓库直接改 HEAD 指向即可
            GitResult head = GitRunner.Run(ProjectDir, new[] { "symbolic-ref", "HEAD", "refs/heads/" + branch }, null, 15000);
            if (!head.Success)
            {
                return SetupResult.Fail("设置初始分支失败：" + head.ErrorText);
            }

            string extra = string.Empty;
            if (createGitignore)
            {
                string path = Path.Combine(ProjectDir, ".gitignore");
                if (File.Exists(path))
                {
                    extra = "（已存在 .gitignore，未覆盖）";
                }
                else
                {
                    // 不带 BOM 的 UTF-8，LF 换行
                    File.WriteAllText(path, UnityGitignoreTemplate, new UTF8Encoding(false));
                    extra = "（已生成 .gitignore）";
                }
            }

            // 此时 .git 就在项目目录，直接写到 ProjectDir
            var created = new List<string>();
            if (createGitattributes && TryCreateFile(ProjectDir, ".gitattributes", GitattributesTemplate))
                created.Add(".gitattributes");
            if (createEditorconfig && TryCreateFile(ProjectDir, ".editorconfig", EditorconfigTemplate))
                created.Add(".editorconfig");
            if (created.Count > 0) extra += "（已生成 " + string.Join("、", created) + "）";

            // 刚创建了 .git，让仓库根目录缓存重新探测
            CLIConstants.ResetCache();
            GitLogger.Log($"已初始化 Git 仓库：{ProjectDir}");
            return SetupResult.Ok($"已初始化仓库，分支：{branch}{extra}");
        }

        /// <summary>仓库根目录下指定配置文件的完整路径。</summary>
        /// <param name="fileName">文件名，如 .gitattributes</param>
        /// <returns>完整路径</returns>
        public static string RepoFilePath(string fileName)
        {
            return Path.Combine(RepoDir, fileName);
        }

        /// <summary>在仓库根目录创建配置文件（不带 BOM 的 UTF-8，LF 换行）；已存在则不覆盖。</summary>
        /// <param name="fileName">文件名，如 .gitattributes</param>
        /// <param name="content">文件内容</param>
        /// <returns>操作结果</returns>
        public static SetupResult CreateRepoFile(string fileName, string content)
        {
            try
            {
                if (File.Exists(RepoFilePath(fileName)))
                    return SetupResult.Ok($"{fileName} 已存在，未覆盖。");

                TryCreateFile(RepoDir, fileName, content);
                string note = fileName == ".gitattributes"
                    ? "\n提示：新增换行规则后，已有文件可能显示为已修改，提交一次即可统一。"
                    : string.Empty;
                return SetupResult.Ok($"已创建 {fileName}。{note}");
            }
            catch (Exception ex)
            {
                return SetupResult.Fail($"创建 {fileName} 失败：{ex.Message}");
            }
        }

        /// <summary>在指定目录写入文件，已存在时跳过。</summary>
        /// <param name="dir">目标目录</param>
        /// <param name="fileName">文件名</param>
        /// <param name="content">文件内容</param>
        /// <returns>true 表示新创建了文件；已存在返回 false</returns>
        private static bool TryCreateFile(string dir, string fileName, string content)
        {
            string path = Path.Combine(dir, fileName);
            if (File.Exists(path)) return false;
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return true;
        }

        /// <summary>仓库根目录下的 .gitignore 路径。</summary>
        public static string GitignorePath => Path.Combine(RepoDir, ".gitignore");

        /// <summary>读取 .gitignore 内容。</summary>
        /// <returns>文件内容；文件不存在返回空字符串</returns>
        public static string ReadGitignore()
        {
            string path = GitignorePath;
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n") : string.Empty;
        }

        /// <summary>保存 .gitignore（UTF-8 无 BOM，统一 LF 换行）。</summary>
        /// <param name="content">完整文件内容</param>
        /// <returns>操作结果</returns>
        public static SetupResult WriteGitignore(string content)
        {
            try
            {
                string text = (content ?? string.Empty).Replace("\r\n", "\n");
                if (text.Length > 0 && !text.EndsWith("\n")) text += "\n";
                File.WriteAllText(GitignorePath, text, new UTF8Encoding(false));
                return SetupResult.Ok("已保存 .gitignore。注意：已被 Git 跟踪的文件不会因此被忽略，需要先 git rm --cached。");
            }
            catch (Exception ex)
            {
                return SetupResult.Fail("保存 .gitignore 失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 从凭据助手里查询已保存的凭据（只返回用户名，令牌不会被读出界面）。
        /// 通过环境变量关闭一切交互式弹窗，查不到就直接失败。
        /// </summary>
        /// <param name="remoteUrl">远程地址（只用来取协议与主机）</param>
        /// <param name="username">输出：已保存的用户名</param>
        /// <returns>找到已保存的凭据返回 true</returns>
        public static bool TryGetSavedCredential(string remoteUrl, out string username)
        {
            username = string.Empty;
            if (!TryParseHttpUrl(remoteUrl, out string protocol, out string host)) return false;

            string input = $"protocol={protocol}\nhost={host}\n\n";
            var env = new System.Collections.Generic.Dictionary<string, string>
            {
                ["GCM_INTERACTIVE"] = "false",
                ["GIT_TERMINAL_PROMPT"] = "0"
            };
            GitResult result = GitRunner.Run(ProjectDir, new[] { "credential", "fill" }, input, 15000, env);
            if (!result.Success) return false;

            bool hasPassword = false;
            foreach (string line in result.StdOut.Split('\n'))
            {
                string row = line.TrimEnd('\r');
                if (row.StartsWith("username=")) username = row.Substring("username=".Length);
                else if (row.StartsWith("password=")) hasPassword = row.Length > "password=".Length;
            }

            return hasPassword;
        }

        /// <summary>推测访问凭据的用户名：优先取远程地址里的用户名，其次是 user.name。</summary>
        /// <param name="remoteUrl">远程地址</param>
        /// <returns>推测的用户名，没有则返回空字符串</returns>
        public static string GuessCredentialUser(string remoteUrl)
        {
            if (Uri.TryCreate((remoteUrl ?? string.Empty).Trim(), UriKind.Absolute, out Uri uri) &&
                !string.IsNullOrEmpty(uri.UserInfo))
            {
                return Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
            }

            return GetConfig("user.name");
        }
        /// <summary>读取 git 配置项（仓库级优先，再到全局，即 git 实际生效的值）。</summary>
        /// <param name="key">配置名，如 user.name</param>
        /// <returns>配置值，没有则返回空字符串</returns>
        public static string GetConfig(string key)
        {
            GitResult result = GitRunner.Run(RepoDir, new[] { "config", "--get", key }, null, 15000);
            return result.Success ? result.StdOut.Trim() : string.Empty;
        }

        /// <summary>读取 git 配置项当前生效的值来自哪一层。</summary>
        /// <param name="key">配置名，如 user.name</param>
        /// <returns>来源：未设置 / 本仓库自定义 / 全局 / 系统 / 其它</returns>
        public static ConfigSource GetConfigSource(string key)
        {
            // 仓库级配置存在，说明是用户在本仓库里自定义过的
            GitResult local = GitRunner.Run(RepoDir, new[] { "config", "--local", "--get", key }, null, 15000);
            if (local.Success) return ConfigSource.Local;

            // --show-origin 输出形如「file:C:/Users/xxx/.gitconfig<TAB>值」，2.8 以上的 git 都支持
            GitResult origin = GitRunner.Run(RepoDir, new[] { "config", "--show-origin", "--get", key }, null, 15000);
            if (!origin.Success) return ConfigSource.NotSet;

            string line = origin.StdOut.Trim();
            int tab = line.IndexOf('\t');
            string where = (tab >= 0 ? line.Substring(0, tab) : line).Replace('\\', '/');
            if (!where.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return ConfigSource.Other;

            string path = where.Substring(5).Trim('"');
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
            bool inHome = home.Length > 0 && path.StartsWith(home, StringComparison.OrdinalIgnoreCase);
            return inHome ? ConfigSource.Global : ConfigSource.System;
        }

        /// <summary>写入仓库级 git 配置；值为空时删除该配置项。</summary>
        /// <param name="key">配置名，如 user.name</param>
        /// <param name="value">配置值</param>
        /// <returns>失败原因；成功返回 null</returns>
        public static string SetLocalConfig(string key, string value)
        {
            GitResult result = string.IsNullOrWhiteSpace(value)
                ? GitRunner.Run(RepoDir, new[] { "config", "--local", "--unset", key }, null, 15000)
                : GitRunner.Run(RepoDir, new[] { "config", "--local", key, value.Trim() }, null, 15000);

            // --unset 在配置项本来就不存在时退出码为 5，不算错误
            if (result.Success || (string.IsNullOrWhiteSpace(value) && result.ExitCode == 5)) return null;
            return result.ErrorText;
        }

        /// <summary>读取名为 origin 的远程仓库地址。</summary>
        /// <returns>地址，没有配置返回空字符串</returns>
        public static string GetOriginUrl()
        {
            GitResult result = GitRunner.Run(RepoDir, new[] { "remote", "get-url", "origin" }, null, 15000);
            return result.Success ? result.StdOut.Trim() : string.Empty;
        }

        /// <summary>设置（新增 / 修改 / 清空）origin 远程仓库地址。</summary>
        /// <param name="url">远程地址；为空表示移除 origin</param>
        /// <returns>操作结果</returns>
        public static SetupResult SetOriginUrl(string url)
        {
            url = (url ?? string.Empty).Trim();
            GitBackend.InvalidateRepoCache();
            bool exists = !string.IsNullOrEmpty(GetOriginUrl());

            GitResult result;
            if (string.IsNullOrEmpty(url))
            {
                if (!exists) return SetupResult.Ok("当前没有配置远程仓库。");
                result = GitRunner.Run(RepoDir, new[] { "remote", "remove", "origin" }, null, 15000);
                return result.Success
                    ? SetupResult.Ok("已移除远程仓库 origin，之后只会做本地提交。")
                    : SetupResult.Fail(result.ErrorText);
            }

            result = exists
                ? GitRunner.Run(RepoDir, new[] { "remote", "set-url", "origin", url }, null, 15000)
                : GitRunner.Run(RepoDir, new[] { "remote", "add", "origin", url }, null, 15000);
            return result.Success ? SetupResult.Ok("已保存远程仓库地址。") : SetupResult.Fail(result.ErrorText);
        }

        /// <summary>
        /// 测试能否访问远程仓库（git ls-remote）。同时验证地址和认证是否有效。
        /// </summary>
        /// <param name="url">要测试的地址（可以是还没保存的）</param>
        /// <returns>操作结果</returns>
        public static SetupResult TestConnection(string url)
        {
            url = (url ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(url)) return SetupResult.Fail("请先填写远程仓库地址。");

            GitResult result = GitRunner.Run(RepoDir, new[] { "ls-remote", "--heads", url }, null, 40000);
            if (result.Success)
            {
                int branches = result.StdOut.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                return SetupResult.Ok(branches == 0
                    ? "连接成功，远程仓库是空的。"
                    : $"连接成功，远程有 {branches} 个分支。");
            }

            return SetupResult.Fail(ExplainRemoteError(result));
        }

        /// <summary>把 git 访问远程时的英文报错翻译成可操作的中文提示。</summary>
        /// <param name="result">失败的命令结果</param>
        /// <returns>中文提示（附原始信息）</returns>
        private static string ExplainRemoteError(GitResult result)
        {
            string raw = result.ErrorText;
            string lower = raw.ToLowerInvariant();
            string hint;

            if (result.TimedOut) hint = "连接超时，请检查网络、代理或地址。";
            else if (lower.Contains("could not read username") || lower.Contains("authentication failed") ||
                     lower.Contains("invalid username or password") || lower.Contains("terminal prompts disabled"))
                hint = "认证失败：请在下方保存访问令牌（HTTPS），或改用已配置密钥的 SSH 地址。";
            else if (lower.Contains("permission denied (publickey)"))
                hint = "SSH 密钥未被远程接受，请确认公钥已添加到账号，且 ssh-agent 已加载私钥。";
            else if (lower.Contains("repository not found") || lower.Contains("not found"))
                hint = "找不到仓库：请检查地址是否正确，以及账号是否有访问权限。";
            else if (lower.Contains("could not resolve host") || lower.Contains("unable to access"))
                hint = "无法访问服务器：请检查网络或代理设置。";
            else hint = "连接失败。";

            return string.IsNullOrEmpty(raw) ? hint : hint + "\n\n" + raw;
        }

        /// <summary>
        /// 把用户名 + 访问令牌交给 git 的凭据助手保存（Windows 为凭据管理器，macOS 为钥匙串）。
        /// 令牌不会写入项目文件。
        /// </summary>
        /// <param name="remoteUrl">远程地址（只用来取协议与主机）</param>
        /// <param name="username">用户名</param>
        /// <param name="token">访问令牌 / 密码</param>
        /// <returns>操作结果</returns>
        public static SetupResult SaveCredential(string remoteUrl, string username, string token)
        {
            if (!TryParseHttpUrl(remoteUrl, out string protocol, out string host))
            {
                return SetupResult.Fail("只有 http(s) 地址需要保存令牌；SSH 地址请使用 SSH 密钥。");
            }

            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(token))
            {
                return SetupResult.Fail("用户名和令牌都不能为空。");
            }

            string note = string.Empty;
            if (string.IsNullOrEmpty(GetConfig("credential.helper")))
            {
                // 没有凭据助手时 approve 会静默丢弃凭据，这里启用最基础的 store
                GitResult set = GitRunner.Run(ProjectDir, new[] { "config", "--global", "credential.helper", "store" },
                    null, 15000);
                if (!set.Success) return SetupResult.Fail("启用凭据助手失败：" + set.ErrorText);
                note = "\n（系统没有配置凭据助手，已启用 store，凭据以明文保存在用户目录的 .git-credentials 中。）";
            }

            string input = $"protocol={protocol}\nhost={host}\nusername={username.Trim()}\npassword={token}\n\n";
            GitResult result = GitRunner.Run(ProjectDir, new[] { "credential", "approve" }, input, 30000);
            return result.Success
                ? SetupResult.Ok($"已保存 {host} 的访问凭据。可以点击「测试连接」验证。" + note)
                : SetupResult.Fail("保存凭据失败：" + result.ErrorText);
        }

        /// <summary>删除凭据助手里保存的该主机的凭据。</summary>
        /// <param name="remoteUrl">远程地址（只用来取协议与主机）</param>
        /// <param name="username">用户名，非空时只删除该用户的凭据</param>
        /// <returns>操作结果</returns>
        public static SetupResult ClearCredential(string remoteUrl, string username)
        {
            if (!TryParseHttpUrl(remoteUrl, out string protocol, out string host))
            {
                return SetupResult.Fail("只有 http(s) 地址保存过令牌。");
            }

            var sb = new StringBuilder();
            sb.Append($"protocol={protocol}\nhost={host}\n");
            if (!string.IsNullOrWhiteSpace(username)) sb.Append($"username={username.Trim()}\n");
            sb.Append('\n');

            GitResult result = GitRunner.Run(ProjectDir, new[] { "credential", "reject" }, sb.ToString(), 30000);
            return result.Success
                ? SetupResult.Ok($"已清除 {host} 的已保存凭据。")
                : SetupResult.Fail("清除凭据失败：" + result.ErrorText);
        }

        /// <summary>从 http(s) 地址里取出协议与主机（含端口）。</summary>
        /// <param name="url">远程地址</param>
        /// <param name="protocol">输出：http 或 https</param>
        /// <param name="host">输出：主机，带端口时形如 host:port</param>
        /// <returns>是 http(s) 地址返回 true；SSH / 本地路径等返回 false</returns>
        private static bool TryParseHttpUrl(string url, out string protocol, out string host)
        {
            protocol = host = null;
            if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out Uri uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

            protocol = uri.Scheme;
            host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            return !string.IsNullOrEmpty(host);
        }
    }
}
