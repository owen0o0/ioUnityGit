using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using IoUnityGit.Constants;
using IoUnityGit.Logger;
using IoUnityGit.Parser;

namespace IoUnityGit.Wrapper
{
    /// <summary>
    /// 基于系统 git 的版本控制操作实现：读取状态、提交、拉取、推送、还原。
    /// 方法都是同步阻塞的，应在后台线程调用，内部不使用任何 Unity API。
    /// 带「错误文本」返回值的方法：返回 null 表示成功，否则为可展示给用户的错误说明。
    /// </summary>
    public static class GitBackend
    {
        // 一次命令行最多携带的路径数，避免超出 Windows 约 32K 字符的命令行长度上限
        private const int PathBatchSize = 100;

        // 后台 fetch 的最小间隔（秒），避免每次刷新都访问网络
        private const double FetchIntervalSeconds = 300;

        private static DateTime lastFetchUtc = DateTime.MinValue;
        private static int fetching;

        // 远程是否存在、以及最近一次状态里的领先/落后提交数。状态刷新后界面不必再单独跑 git
        private static readonly object repoCacheLock = new object();
        private static int cachedHasRemote = -1;
        private static bool cachedSyncValid;
        private static int cachedAhead;
        private static int cachedBehind;
        // 每次作废缓存都加一，用来丢掉推送前已经开始、推送后才写回的旧计数
        private static int syncCacheEpoch;

        private static string Root => CLIConstants.WorkingDirectory;

        /// <summary>远程配置或仓库状态可能已变化时，丢掉远程与同步计数缓存。</summary>
        public static void InvalidateRepoCache()
        {
            lock (repoCacheLock)
            {
                cachedHasRemote = -1;
                cachedSyncValid = false;
                syncCacheEpoch++;
            }
        }

        /// <summary>读取当前同步计数缓存的世代号，供稍后写回时判断是否已经过期。</summary>
        /// <returns>当前世代号</returns>
        public static int SyncCacheEpoch
        {
            get
            {
                lock (repoCacheLock)
                {
                    return syncCacheEpoch;
                }
            }
        }

        #region 仓库检测

        /// <summary>检查工作目录是否位于 git 仓库内。</summary>
        /// <param name="error">不是仓库（或 git 报错）时的原因</param>
        /// <returns>是 git 工作区返回 true</returns>
        public static bool IsInsideWorkTree(out string error)
        {
            GitResult result = GitRunner.Run(Root, new[] { "rev-parse", "--is-inside-work-tree" }, null, 15000);
            if (result.Success && result.StdOut.Trim() == "true")
            {
                error = null;
                return true;
            }

            error = result.ErrorText;
            return false;
        }

        /// <summary>仓库是否配置了至少一个远程。</summary>
        public static bool HasRemote()
        {
            lock (repoCacheLock)
            {
                if (cachedHasRemote >= 0) return cachedHasRemote == 1;
            }

            GitResult result = GitRunner.Run(Root, new[] { "remote" }, null, 15000);
            bool hasRemote = result.Success && !string.IsNullOrWhiteSpace(result.StdOut);
            lock (repoCacheLock)
            {
                cachedHasRemote = hasRemote ? 1 : 0;
            }

            return hasRemote;
        }

        /// <summary>当前分支是否已设置上游分支。</summary>
        public static bool HasUpstream()
        {
            GitResult result = GitRunner.Run(Root,
                new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" }, null, 15000);
            return result.Success;
        }

        /// <summary>
        /// 统计本地与远程之间的提交差异，用于界面决定是否显示「推送」「拉取」按钮和提示。
        /// 「落后」的数量对比的是上次 fetch 的结果，本方法不联网。
        /// </summary>
        /// <param name="ahead">本地领先（待推送）的提交数；-1 表示没有配置远程</param>
        /// <param name="behind">本地落后（远程有新提交、待拉取）的提交数；没有上游分支时为 0</param>
        public static void GetSyncCounts(out int ahead, out int behind)
        {
            ahead = -1;
            behind = 0;
            if (!HasRemote()) return;

            lock (repoCacheLock)
            {
                if (cachedSyncValid)
                {
                    ahead = cachedAhead;
                    behind = cachedBehind;
                    return;
                }
            }

            ahead = 0;
            int epoch = SyncCacheEpoch;

            // 一次算出领先/落后，避免再分别查 HEAD、上游和两次 rev-list
            GitResult counts = GitRunner.Run(Root,
                new[] { "rev-list", "--left-right", "--count", "@{u}...HEAD" }, null, 15000);
            if (counts.Success)
            {
                string[] parts = counts.StdOut.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    int.TryParse(parts[0], out behind);
                    int.TryParse(parts[1], out ahead);
                }

                StoreSyncCounts(ahead, behind, epoch);
                return;
            }

            // 没有上游或还没有任何提交：整个分支都还没推送过；未出生分支时计数为 0
            ahead = CountCommits("HEAD");
            StoreSyncCounts(ahead, 0, epoch);
        }

        /// <summary>若状态刷新已经算出同步计数，直接取缓存，避免界面再跑一遍 git。</summary>
        /// <param name="ahead">本地领先的提交数；-1 表示没有配置远程</param>
        /// <param name="behind">本地落后的提交数</param>
        /// <returns>缓存有效时返回 true</returns>
        public static bool TryGetCachedSyncCounts(out int ahead, out int behind)
        {
            lock (repoCacheLock)
            {
                if (cachedHasRemote == 0)
                {
                    ahead = -1;
                    behind = 0;
                    return true;
                }

                if (cachedSyncValid && cachedHasRemote == 1)
                {
                    ahead = cachedAhead;
                    behind = cachedBehind;
                    return true;
                }
            }

            ahead = 0;
            behind = 0;
            return false;
        }

        /// <summary>记下最近一次算出的领先/落后提交数。</summary>
        /// <param name="ahead">本地领先的提交数</param>
        /// <param name="behind">本地落后的提交数</param>
        private static void StoreSyncCounts(int ahead, int behind)
        {
            StoreSyncCounts(ahead, behind, SyncCacheEpoch);
        }

        /// <summary>按指定世代号写入同步计数；期间缓存已被作废时丢弃这次结果。</summary>
        /// <param name="ahead">本地领先的提交数</param>
        /// <param name="behind">本地落后的提交数</param>
        /// <param name="epoch">开始计算时的缓存世代号</param>
        private static void StoreSyncCounts(int ahead, int behind, int epoch)
        {
            lock (repoCacheLock)
            {
                if (epoch != syncCacheEpoch) return;

                cachedAhead = ahead;
                cachedBehind = behind;
                cachedSyncValid = true;
            }
        }

        /// <summary>提交、推送、拉取等会改仓库的操作之后，同步计数缓存作废。</summary>
        public static void InvalidateSyncCache()
        {
            lock (repoCacheLock)
            {
                cachedSyncValid = false;
                syncCacheEpoch++;
            }
        }

        /// <summary>统计一个提交范围内的提交数。</summary>
        /// <param name="range">git 提交范围，如 <c>HEAD..@{u}</c></param>
        /// <returns>提交数；git 失败时返回 0</returns>
        private static int CountCommits(string range)
        {
            GitResult result = GitRunner.Run(Root, new[] { "rev-list", "--count", range }, null, 15000);
            return result.Success && int.TryParse(result.StdOut.Trim(), out int count) ? count : 0;
        }

        /// <summary>让下一次状态刷新立即去远程 fetch（忽略 5 分钟的最小间隔），用于用户手动点击刷新。</summary>
        public static void InvalidateFetchTimer()
        {
            lastFetchUtc = DateTime.MinValue;
        }
        /// <summary>取推送用的远程名：优先 origin，否则取第一个远程。</summary>
        private static string GetPushRemote()
        {
            GitResult result = GitRunner.Run(Root, new[] { "remote" }, null, 15000);
            if (!result.Success) return null;

            string[] remotes = result.StdOut.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (remotes.Length == 0) return null;
            return remotes.Contains("origin") ? "origin" : remotes[0].Trim();
        }

        #endregion

        #region 状态

        /// <summary>
        /// 读取工作区状态，并转换成界面使用的 <see cref="CLIStatus"/> 结构。
        /// 状态码：A 新增 / M 修改 / D 删除 / C 冲突。
        /// </summary>
        /// <param name="status">成功时返回的状态数据</param>
        /// <param name="error">失败时的原因</param>
        /// <returns>是否成功</returns>
        public static bool TryReadStatus(out CLIStatus status, out string error)
        {
            status = null;

            // --no-optional-locks：状态刷新不去抢 index.lock，避免与用户的提交/Unity 的其它 git 操作互相阻塞
            int epoch = SyncCacheEpoch;
            GitResult result = GitRunner.Run(Root, new[]
            {
                // -b：同一条命令带上分支和上游，省掉后面单独查分支、查上游的两次 git 进程
                "--no-optional-locks", "status", "--porcelain=v1", "-b", "-z", "--untracked-files=all", "--no-renames"
            }, null, 60000);

            if (!result.Success)
            {
                error = result.ErrorText;
                return false;
            }

            var staged = new Dictionary<string, string>();
            var notStaged = new Dictionary<string, string>();
            string branch;
            bool hasUpstream;
            int ahead;
            int behind;
            bool behindKnown;
            ParseBranchHeader(result.StdOut, out branch, out hasUpstream, out ahead, out behind, out behindKnown);

            foreach (var kv in ParseStatusEntries(result.StdOut))
            {
                char x = kv.Value.Item1;
                char y = kv.Value.Item2;
                string path = kv.Key;

                if (x == '?' && y == '?')
                {
                    // 未跟踪文件视为「新增」
                    notStaged[path] = "A";
                }
                else if (IsUnmerged(x, y))
                {
                    notStaged[path] = "C";
                }
                else
                {
                    if (x != ' ') staged[path] = MapStatusCode(x);
                    if (y != ' ') notStaged[path] = MapStatusCode(y);
                }
            }

            // 对应资源已被忽略的孤儿 .meta（如 Thumbs.db.meta）不交给界面，否则会显示成「只有 meta 变化」
            RemoveMetasOfIgnoredAssets(staged, notStaged);

            status = new CLIStatus
            {
                CurrentBranch = branch,
                Staged = staged,
                NotStaged = notStaged,
                // 没有文件锁功能，但必须给非 null 值，DataManager 才会触发状态刷新事件
                LockedFiles = new Dictionary<string, string>(),
                // 本地没有落后远程时，过期文件列表一定为空，不必再跑一遍 diff
                OutdatedFiles = GetOutdatedFiles(hasUpstream, behind, behindKnown)
            };

            // 先确认有没有远程，界面随后取同步计数时就不必再跑 git
            HasRemote();

            // 有上游时，-b 头里已经带了领先/落后数量，界面刷新同步状态时可以直接用
            if (hasUpstream && behindKnown)
            {
                StoreSyncCounts(ahead, behind, epoch);
            }
            else if (epoch == SyncCacheEpoch)
            {
                InvalidateSyncCache();
            }

            error = null;
            return true;
        }

        /// <summary>
        /// 从状态里去掉「对应资源已被 git 忽略」的 .meta。
        /// 资源本身也在改动列表里时保留 .meta，交给界面和资源合并显示。
        /// 已纳入版本管理的路径不会被 check-ignore 判为忽略，因此只改了 .meta 的正常资源仍会显示。
        /// </summary>
        /// <param name="staged">暂存区状态，会被原地修改</param>
        /// <param name="notStaged">工作区状态，会被原地修改</param>
        private static void RemoveMetasOfIgnoredAssets(Dictionary<string, string> staged,
            Dictionary<string, string> notStaged)
        {
            var bases = new HashSet<string>(StringComparer.Ordinal);
            CollectMetaBases(staged, bases);
            CollectMetaBases(notStaged, bases);
            if (bases.Count == 0) return;

            bases.RemoveWhere(path => staged.ContainsKey(path) || notStaged.ContainsKey(path));
            if (bases.Count == 0) return;

            // check-ignore：有路径被忽略时退出码为 0，全部都没被忽略时退出码为 1
            string stdin = string.Join("\0", bases) + "\0";
            GitResult result = GitRunner.Run(Root, new[] { "check-ignore", "-z", "--stdin" }, stdin, 15000);
            if (result.ExitCode != 0 || string.IsNullOrEmpty(result.StdOut)) return;

            var ignored = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in result.StdOut.Split('\0'))
            {
                if (!string.IsNullOrEmpty(path)) ignored.Add(path);
            }

            RemoveIgnoredMetas(staged, ignored);
            RemoveIgnoredMetas(notStaged, ignored);
        }

        /// <summary>收集状态里所有 .meta 对应的资源路径（去掉末尾的 .meta）。</summary>
        /// <param name="files">状态字典</param>
        /// <param name="bases">收集结果</param>
        private static void CollectMetaBases(Dictionary<string, string> files, HashSet<string> bases)
        {
            foreach (string path in files.Keys)
            {
                if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && path.Length > 5)
                    bases.Add(path.Substring(0, path.Length - 5));
            }
        }

        /// <summary>删除对应资源已被忽略的 .meta 条目。</summary>
        /// <param name="files">状态字典，会被原地修改</param>
        /// <param name="ignoredBases">已被 git 忽略的资源路径</param>
        private static void RemoveIgnoredMetas(Dictionary<string, string> files, HashSet<string> ignoredBases)
        {
            var remove = new List<string>();
            foreach (string path in files.Keys)
            {
                if (!path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || path.Length <= 5) continue;
                if (ignoredBases.Contains(path.Substring(0, path.Length - 5))) remove.Add(path);
            }

            foreach (string path in remove) files.Remove(path);
        }

        /// <summary>解析 <c>status --porcelain=v1 -z</c> 的输出。</summary>
        /// <param name="output">原始输出（以 NUL 分隔）</param>
        /// <returns>路径 → (暂存区状态字符, 工作区状态字符)</returns>
        private static Dictionary<string, Tuple<char, char>> ParseStatusEntries(string output)
        {
            var entries = new Dictionary<string, Tuple<char, char>>();
            foreach (string entry in output.Split('\0'))
            {
                // 格式："XY 路径"，至少 4 个字符；"## " 开头的是 -b 带上的分支行
                if (entry.Length < 4) continue;
                if (entry[0] == '#') continue;
                if (entry[0] == '!' && entry[1] == '!') continue;

                entries[entry.Substring(3)] = Tuple.Create(entry[0], entry[1]);
            }

            return entries;
        }

        private static bool IsUnmerged(char x, char y)
        {
            return x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D');
        }

        private static string MapStatusCode(char code)
        {
            switch (code)
            {
                case 'A': return "A";
                case 'D': return "D";
                default: return "M"; // M / T / R / C 都归为修改
            }
        }

        /// <summary>从 <c>status -b</c> 的首行解析当前分支、上游，以及领先/落后提交数。</summary>
        /// <param name="output">status 的原始输出</param>
        /// <param name="branch">当前分支名；分离 HEAD 时为 HEAD</param>
        /// <param name="hasUpstream">已设置上游分支时为 true</param>
        /// <param name="ahead">本地领先上游的提交数</param>
        /// <param name="behind">本地落后上游的提交数</param>
        /// <param name="behindKnown">成功从头信息读出落后数量时为 true</param>
        private static void ParseBranchHeader(string output, out string branch, out bool hasUpstream,
            out int ahead, out int behind, out bool behindKnown)
        {
            branch = "HEAD";
            hasUpstream = false;
            ahead = 0;
            behind = 0;
            behindKnown = false;
            if (string.IsNullOrEmpty(output)) return;

            int end = output.IndexOf('\0');
            string header = end >= 0 ? output.Substring(0, end) : output;
            if (!header.StartsWith("## ", StringComparison.Ordinal)) return;

            string rest = header.Substring(3);
            const string noCommits = "No commits yet on ";
            if (rest.StartsWith(noCommits, StringComparison.Ordinal))
            {
                rest = rest.Substring(noCommits.Length);
            }

            ParseTrackingCounts(rest, out ahead, out behind, out behindKnown);

            int dots = rest.IndexOf("...", StringComparison.Ordinal);
            if (dots >= 0)
            {
                branch = rest.Substring(0, dots);
                hasUpstream = true;
                return;
            }

            int space = rest.IndexOf(' ');
            branch = space >= 0 ? rest.Substring(0, space) : rest;
            if (string.IsNullOrEmpty(branch)) branch = "HEAD";
        }

        /// <summary>从分支头里的 <c>[ahead N, behind M]</c> 读出领先/落后数量。</summary>
        /// <param name="rest">去掉 <c>## </c> 后的分支头</param>
        /// <param name="ahead">本地领先的提交数</param>
        /// <param name="behind">本地落后的提交数</param>
        /// <param name="known">读出数量或确认双方都是 0 时为 true</param>
        private static void ParseTrackingCounts(string rest, out int ahead, out int behind, out bool known)
        {
            ahead = 0;
            behind = 0;
            known = false;
            if (string.IsNullOrEmpty(rest) || rest.IndexOf("...", StringComparison.Ordinal) < 0) return;

            int open = rest.IndexOf('[');
            int close = rest.LastIndexOf(']');
            if (open < 0 || close <= open)
            {
                // 有上游但没有方括号：领先和落后都是 0
                known = true;
                return;
            }

            string info = rest.Substring(open + 1, close - open - 1);
            known = true;
            if (info.IndexOf("gone", StringComparison.Ordinal) >= 0) return;

            ahead = ReadCountAfter(info, "ahead ");
            behind = ReadCountAfter(info, "behind ");
        }

        /// <summary>读取标签后面的整数，没有该标签时返回 0。</summary>
        /// <param name="text">待解析文本</param>
        /// <param name="label">数量前的标签，如 <c>ahead </c></param>
        /// <returns>解析出的数量</returns>
        private static int ReadCountAfter(string text, string label)
        {
            int index = text.IndexOf(label, StringComparison.Ordinal);
            if (index < 0) return 0;

            index += label.Length;
            int value = 0;
            while (index < text.Length && text[index] >= '0' && text[index] <= '9')
            {
                value = value * 10 + (text[index] - '0');
                index++;
            }

            return value;
        }

        /// <summary>
        /// 取「远程已有、本地尚未合并」的文件列表（对比的是上次 fetch 的结果，不联网）。
        /// 没有上游分支，或已经确认没有落后提交时，返回空列表。
        /// </summary>
        /// <param name="hasUpstream">当前分支是否已设置上游</param>
        /// <param name="behind">本地落后上游的提交数</param>
        /// <param name="behindKnown">落后数量是否已经从头信息读出</param>
        /// <returns>过期文件路径列表</returns>
        private static List<string> GetOutdatedFiles(bool hasUpstream, int behind, bool behindKnown)
        {
            var files = new List<string>();
            if (!hasUpstream) return files;
            if (behindKnown && behind <= 0) return files;

            GitResult result = GitRunner.Run(Root,
                new[] { "diff", "--name-only", "-z", "--no-renames", "HEAD...@{u}" }, null, 30000);
            if (!result.Success) return files;

            files.AddRange(result.StdOut.Split('\0').Where(p => !string.IsNullOrEmpty(p)));
            return files;
        }

        /// <summary>
        /// 为状态生成一个「内容指纹」，用于判断自动刷新时数据是否真的变化，避免无意义地重建界面。
        /// </summary>
        /// <param name="status">状态数据</param>
        /// <returns>指纹字符串</returns>
        public static string Signature(CLIStatus status)
        {
            var sb = new StringBuilder();
            sb.Append(status.CurrentBranch).Append('\n');
            foreach (var kv in status.Staged.OrderBy(k => k.Key, StringComparer.Ordinal))
                sb.Append('S').Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            foreach (var kv in status.NotStaged.OrderBy(k => k.Key, StringComparer.Ordinal))
                sb.Append('N').Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            foreach (string path in status.OutdatedFiles.OrderBy(p => p, StringComparer.Ordinal))
                sb.Append('O').Append(path).Append('\n');
            return sb.ToString();
        }

        /// <summary>
        /// 如果距离上次 fetch 已超过间隔，则在后台线程执行一次 fetch，用于发现远程的新提交（文件「过期」图标）。
        /// </summary>
        /// <param name="onFetched">fetch 成功后的回调（在后台线程触发）</param>
        public static void FetchIfStaleAsync(Action onFetched)
        {
            if ((DateTime.UtcNow - lastFetchUtc).TotalSeconds < FetchIntervalSeconds) return;
            if (Interlocked.Exchange(ref fetching, 1) == 1) return;

            // 无论成败都先记下时间，网络不通时不会反复重试
            lastFetchUtc = DateTime.UtcNow;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!HasRemote()) return;

                    GitResult result = GitRunner.Run(Root, new[] { "fetch", "--quiet" }, null, 30000);
                    if (result.Success)
                    {
                        onFetched?.Invoke();
                    }
                    else
                    {
                        GitLogger.Log($"后台 fetch 失败：{result.ErrorText}");
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref fetching, 0);
                }
            });
        }

        /// <summary>读取 git 配置里的提交者信息。</summary>
        /// <returns>当前用户；未配置姓名/邮箱时对应字段为空串</returns>
        public static CLIUser GetCurrentUser()
        {
            string name = string.Empty;
            string email = string.Empty;

            // 一次读出姓名和邮箱，避免连着启动两次 git config
            GitResult result = GitRunner.Run(Root,
                new[] { "config", "--get-regexp", "^user\\.(name|email)$" }, null, 15000);
            if (result.Success)
            {
                foreach (string line in result.StdOut.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("user.name ", StringComparison.Ordinal))
                        name = line.Substring("user.name ".Length).Trim();
                    else if (line.StartsWith("user.email ", StringComparison.Ordinal))
                        email = line.Substring("user.email ".Length).Trim();
                }
            }
            else
            {
                name = ReadConfig("user.name");
                email = ReadConfig("user.email");
            }

            return new CLIUser
            {
                Id = email,
                Email = email,
                Name = string.IsNullOrEmpty(name) ? "Unknown User" : name,
                Current = "1"
            };
        }

        private static string ReadConfig(string key)
        {
            GitResult result = GitRunner.Run(Root, new[] { "config", "--get", key }, null, 15000);
            return result.Success ? result.StdOut.Trim() : string.Empty;
        }

        #endregion

        #region 提交 / 同步

        /// <summary>
        /// 同步：提交选中的文件 → 拉取远程（rebase）→ 推送。
        /// 没有远程时只做本地提交。
        /// </summary>
        /// <param name="message">提交信息</param>
        /// <param name="files">要提交的文件（相对仓库根目录的路径）；为空时提交全部改动</param>
        /// <param name="progress">进度文本回调，用于更新界面</param>
        /// <param name="headChanged">拉取是否带来了新的提交（需要刷新 AssetDatabase）</param>
        /// <returns>null 表示成功，否则为错误说明</returns>
        public static string Sync(string message, string[] files, Action<string> progress, out bool headChanged)
        {
            headChanged = false;
            InvalidateSyncCache();

            progress("正在提交…");
            string error = files == null || files.Length == 0 ? CommitAll(message) : CommitFiles(message, files);
            if (error != null) return error;

            if (!HasRemote())
            {
                GitLogger.Log("仓库没有配置远程，仅完成本地提交。");
                return null;
            }

            if (HasUpstream())
            {
                progress("正在拉取远程更新…");
                string before = GetHeadCommit();
                error = PullRebase();
                headChanged = before != GetHeadCommit();
                if (error != null) return error;
            }

            // 该文案被界面识别：收到后会立刻刷新文件列表，让提交完成的状态马上显示
            progress("Pushing git changes");
            return Push();
        }

        /// <summary>只提交选中的文件（先清空暂存区，再逐批暂存选中文件）。</summary>
        /// <param name="message">提交信息</param>
        /// <param name="files">要提交的文件路径</param>
        /// <returns>null 表示成功（包含「没有可提交内容」），否则为错误说明</returns>
        public static string CommitFiles(string message, string[] files)
        {
            InvalidateSyncCache();

            // 先取消全部暂存，保证只提交用户勾选的文件（未出生分支上 reset 可能失败，可以忽略）
            GitRunner.Run(Root, new[] { "reset", "-q" }, null, 60000);

            string error = StageFiles(files);
            if (error != null) return error;

            return CommitStaged(message);
        }

        /// <summary>暂存全部改动并提交。</summary>
        /// <param name="message">提交信息</param>
        /// <returns>null 表示成功，否则为错误说明</returns>
        public static string CommitAll(string message)
        {
            InvalidateSyncCache();
            GitResult add = GitRunner.Run(Root, new[] { "add", "-A" }, null, 300000);
            if (!add.Success) return $"暂存文件失败：{add.ErrorText}";

            return CommitStaged(message);
        }

        private static string CommitStaged(string message)
        {
            // diff --cached --quiet：退出码 0 = 暂存区无差异，1 = 有差异
            GitResult diff = GitRunner.Run(Root, new[] { "diff", "--cached", "--quiet" }, null, 60000);
            if (diff.ExitCode == 0)
            {
                GitLogger.Log("没有需要提交的内容。");
                return null;
            }

            if (diff.ExitCode != 1) return $"检查暂存区失败：{diff.ErrorText}";

            // 提交信息走标准输入，避免命令行转义和编码问题；whitespace 清理模式不会吞掉以 # 开头的行
            GitResult commit = GitRunner.Run(Root, new[] { "commit", "--cleanup=whitespace", "-F", "-" }, message,
                300000);
            return commit.Success ? null : $"提交失败：{commit.ErrorText}";
        }

        /// <summary>
        /// 暂存一批文件。优先用 <c>--pathspec-from-file</c> 通过标准输入一次性传入全部路径（只启动一个 git 进程，
        /// 文件成千上万时比分批快得多，也没有命令行长度限制）；失败（路径不存在 / git 版本低于 2.25）时退回分批逐个处理。
        /// </summary>
        /// <param name="files">要暂存的文件路径</param>
        /// <returns>null 表示成功，否则为错误说明</returns>
        private static string StageFiles(string[] files)
        {
            if (files.Length > PathBatchSize)
            {
                string input = string.Join("\0", files.Select(f => f.Replace('\\', '/'))) + "\0";
                GitResult fast = GitRunner.Run(Root,
                    new[] { "--literal-pathspecs", "add", "-A", "--pathspec-from-file=-", "--pathspec-file-nul" },
                    input, 600000);
                if (fast.Success) return null;

                GitLogger.LogWarning("一次性暂存失败，改为分批暂存：" + fast.ErrorText);
            }

            return StageFilesInBatches(files);
        }

        /// <summary>分批暂存文件；某批失败时逐个重试，并跳过已经不存在的路径。</summary>
        /// <param name="files">要暂存的文件路径</param>
        /// <returns>null 表示成功，否则为错误说明</returns>
        private static string StageFilesInBatches(string[] files)
        {
            foreach (string[] batch in Batches(files))
            {
                var args = new List<string> { "--literal-pathspecs", "add", "-A", "--" };
                args.AddRange(batch);

                GitResult result = GitRunner.Run(Root, args, null, 300000);
                if (result.Success) continue;

                // 批量失败多半是其中某个路径已不存在，逐个重试并跳过「没有匹配」的路径
                foreach (string file in batch)
                {
                    GitResult single = GitRunner.Run(Root,
                        new[] { "--literal-pathspecs", "add", "-A", "--", file }, null, 120000);
                    if (single.Success) continue;

                    if (single.StdErr.Contains("did not match any files"))
                    {
                        GitLogger.LogWarning($"跳过不存在的路径：{file}");
                        continue;
                    }

                    return $"暂存文件失败（{file}）：{single.ErrorText}";
                }
            }

            return null;
        }

        /// <summary>拉取远程并 rebase；失败时自动取消，保持工作区回到拉取前的状态。</summary>
        /// <returns>null 表示成功，否则为错误说明</returns>
        public static string PullRebase()
        {
            // --autostash：工作区里还有未提交的改动时，先暂存再恢复，否则 rebase 会被拒绝
            GitResult result = GitRunner.Run(Root, new[] { "pull", "--rebase", "--autostash" }, null, 300000);
            if (result.Success) return null;

            // 冲突时 rebase 会停在中间状态，这里主动取消，避免 Unity 资源被写入冲突标记
            GitRunner.Run(Root, new[] { "rebase", "--abort" }, null, 60000);

            return "拉取远程更新失败（若存在冲突，已自动取消合并，请先用 Git 工具解决冲突）：" + result.ErrorText;
        }

        /// <summary>推送当前分支；没有上游分支时自动设置上游。没有远程则跳过。</summary>
        /// <returns>null 表示成功，否则为错误说明</returns>
        public static string Push()
        {
            InvalidateSyncCache();
            string remote = GetPushRemote();
            if (remote == null) return null;

            string[] args = HasUpstream()
                ? new[] { "push" }
                : new[] { "push", "-u", remote, "HEAD" };

            GitResult result = GitRunner.Run(Root, args, null, 300000);
            // 推送结束后再作废一次，避免推送期间读到的旧计数继续留在缓存里
            InvalidateSyncCache();
            return result.Success ? null : $"推送失败：{result.ErrorText}";
        }

        /// <summary>仅拉取远程更新（rebase）。</summary>
        /// <param name="headChanged">拉取是否带来了新的提交</param>
        /// <returns>null 表示成功，否则为错误说明</returns>
        public static string Pull(out bool headChanged)
        {
            headChanged = false;
            InvalidateSyncCache();
            if (!HasRemote()) return "仓库没有配置远程。";
            if (!HasUpstream()) return "当前分支没有设置上游分支，无法拉取。";

            string before = GetHeadCommit();
            string error = PullRebase();
            headChanged = before != GetHeadCommit();
            InvalidateSyncCache();
            return error;
        }

        private static string GetHeadCommit()
        {
            GitResult result = GitRunner.Run(Root, new[] { "rev-parse", "-q", "--verify", "HEAD" }, null, 15000);
            return result.Success ? result.StdOut.Trim() : string.Empty;
        }

        #endregion

        #region 还原

        /// <summary>
        /// 把选中的文件还原到最后一次提交的状态：
        /// 未跟踪文件直接删除，新暂存的文件移出版本库并删除，已跟踪文件恢复为 HEAD 版本。
        /// </summary>
        /// <param name="files">要还原的文件（相对仓库根目录的路径）</param>
        /// <returns>null 表示成功，否则为错误说明</returns>
        public static string RevertFiles(string[] files)
        {
            if (files == null || files.Length == 0) return "没有选中要还原的文件。";
            InvalidateSyncCache();

            GitResult statusResult = GitRunner.Run(Root, new[]
            {
                "--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames"
            }, null, 60000);
            if (!statusResult.Success) return $"读取状态失败：{statusResult.ErrorText}";

            var entries = new Dictionary<string, Tuple<char, char>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in ParseStatusEntries(statusResult.StdOut)) entries[kv.Key] = kv.Value;

            var untracked = new List<string>();
            var added = new List<string>();
            var tracked = new List<string>();

            foreach (string file in files.Select(f => f.Replace('\\', '/')).Distinct())
            {
                Tuple<char, char> state;
                if (!entries.TryGetValue(file, out state)) continue; // 已经没有改动

                if (state.Item1 == '?') untracked.Add(file);
                else if (state.Item1 == 'A') added.Add(file);
                else tracked.Add(file);
            }

            string error = RunBatches(new[] { "--literal-pathspecs", "clean", "-f", "-q", "--" }, untracked, "删除未跟踪文件");
            if (error != null) return error;

            error = RunBatches(new[] { "--literal-pathspecs", "rm", "-f", "-q", "--ignore-unmatch", "--" }, added,
                "移除新增文件");
            if (error != null) return error;

            return RunBatches(new[] { "--literal-pathspecs", "checkout", "HEAD", "--" }, tracked, "还原文件");
        }

        private static string RunBatches(string[] prefixArgs, List<string> paths, string actionName)
        {
            foreach (string[] batch in Batches(paths))
            {
                var args = new List<string>(prefixArgs);
                args.AddRange(batch);

                GitResult result = GitRunner.Run(Root, args, null, 300000);
                if (!result.Success) return $"{actionName}失败：{result.ErrorText}";
            }

            return null;
        }

        #endregion

        /// <summary>把路径列表切成若干批，每批不超过 <see cref="PathBatchSize"/> 个。</summary>
        /// <param name="paths">路径集合</param>
        /// <returns>分批后的路径数组</returns>
        private static IEnumerable<string[]> Batches(IEnumerable<string> paths)
        {
            var current = new List<string>(PathBatchSize);
            foreach (string path in paths)
            {
                current.Add(path.Replace('\\', '/'));
                if (current.Count == PathBatchSize)
                {
                    yield return current.ToArray();
                    current.Clear();
                }
            }

            if (current.Count > 0) yield return current.ToArray();
        }
    }
}
