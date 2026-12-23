using System;
using System.Collections.Generic;
using System.Threading;
using IoUnityGit.Enums;
using IoUnityGit.Events;
using IoUnityGit.Logger;
using IoUnityGit.Parser;
using UnityEditor;
using UnityEngine;

namespace IoUnityGit.Wrapper
{
    /// <summary>
    /// 命令执行入口的回调委托。
    /// </summary>
    public delegate void Callback();

    /// <summary>
    /// 静态封装：把界面发起的操作（状态、提交、同步、还原…）交给 <see cref="GitBackend"/> 执行，
    /// 并通过事件把进度与结果通知界面。
    /// 直接调用系统 git，不需要安装任何额外软件。
    /// </summary>
    public static class CLIWrapper
    {
        private static readonly CommandQueue _commandQueue = new CommandQueue();
        private static readonly object statusLock = new object();

        // 为 true 时，Status 会排到其它命令之后执行；界面在「后台推送」阶段会把它置为 false
        public static bool isStatusQueuedAfterCommand = false;

        private static bool isRefreshing = false;
        private static readonly Queue<Action> refreshQueue = new Queue<Action>();

        public static bool isWindowActive = false;

        // 上一次状态的内容指纹，用于自动刷新时跳过无变化的更新
        private static string lastStatusSignature;

        // 上一次通知界面的领先/落后提交数；文件没变但推送状态变了时，仍要刷新按钮
        private static int lastAhead = int.MinValue;
        private static int lastBehind = int.MinValue;

        // 后台状态刷新合并：进行中又来了新请求时，结束后再跑一轮，避免堆积大量线程
        private static int backgroundStatusRunning;
        private static int backgroundStatusQueued;
        private static int backgroundStatusFull;

        // 正在执行的「会修改仓库」的命令数量
        private static int busyCount;

        /// <summary>当前是否有提交/同步/还原等命令正在执行。</summary>
        public static bool IsBusy => Volatile.Read(ref busyCount) > 0;

        /// <summary>输出 git 可执行文件路径（调试用）。</summary>
        public static void CLIPath() => GitLogger.Log(GitRunner.GitPath);

        #region 状态

        /// <summary>刷新文件状态（完整流程：无论是否有变化都会通知界面）。</summary>
        public static void Status()
        {
            if (isStatusQueuedAfterCommand)
            {
                // 让状态刷新排在当前命令之后
                _commandQueue.EnqueueCommand(() => RunStatus(false));
            }
            else
            {
                RunStatusOnBackgroundThread(false);
            }
        }

        /// <summary>刷新文件状态，但数据没有变化时静默返回（用于窗口获得焦点、资源变化等自动触发的场景）。</summary>
        public static void StatusIfChanged()
        {
            RunStatusOnBackgroundThread(true);
        }

        private static void RunStatusOnBackgroundThread(bool onlyIfChanged)
        {
            if (!onlyIfChanged) Interlocked.Exchange(ref backgroundStatusFull, 1);
            Interlocked.Exchange(ref backgroundStatusQueued, 1);

            // 已有一轮在跑：只做标记，等它结束后再合并执行
            if (Interlocked.CompareExchange(ref backgroundStatusRunning, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(_ => DrainBackgroundStatus());
        }

        /// <summary>把排队中的后台状态刷新合并执行完。</summary>
        private static void DrainBackgroundStatus()
        {
            try
            {
                while (Interlocked.Exchange(ref backgroundStatusQueued, 0) == 1)
                {
                    bool full = Interlocked.Exchange(ref backgroundStatusFull, 0) == 1;
                    RunStatus(!full);
                }
            }
            finally
            {
                Interlocked.Exchange(ref backgroundStatusRunning, 0);

                // 结束瞬间又来了新请求时补跑一轮，避免漏刷新
                if (Volatile.Read(ref backgroundStatusQueued) == 1)
                {
                    RunStatusOnBackgroundThread(Volatile.Read(ref backgroundStatusFull) == 0);
                }
            }
        }

        private static void RunStatus(bool onlyIfChanged)
        {
            bool notifyUi = true;

            // 串行化状态读取，防止多个刷新同时跑、旧结果覆盖新结果
            lock (statusLock)
            {
                try
                {
                    CLIStatus status;
                    string error;
                    if (GitBackend.TryReadStatus(out status, out error))
                    {
                        string signature = GitBackend.Signature(status);
                        int ahead;
                        int behind;
                        bool haveCounts = GitBackend.TryGetCachedSyncCounts(out ahead, out behind);
                        bool syncChanged = haveCounts && (ahead != lastAhead || behind != lastBehind);
                        if (haveCounts)
                        {
                            lastAhead = ahead;
                            lastBehind = behind;
                        }

                        if (onlyIfChanged && signature == lastStatusSignature && !syncChanged)
                        {
                            // 文件没变也要继续走后面的 fetch，否则长时间不改文件时远程检查会停住
                            notifyUi = false;
                        }
                        else
                        {
                            lastStatusSignature = signature;
                            DataManager.UpdateData(status);
                        }
                    }
                    else
                    {
                        lastStatusSignature = null;
                        GitBackend.InvalidateSyncCache();
                        LogErrorOnMainThread($"[Git] 读取状态失败：{error}");
                    }
                }
                catch (Exception ex)
                {
                    lastStatusSignature = null;
                    GitBackend.InvalidateSyncCache();
                    LogErrorOnMainThread($"[Git] 读取状态出错：{ex.Message}");
                }

                if (notifyUi)
                {
                    GitEvents.RaiseCommandOutputReceived($"{Command.Status} Command Completed");
                    QueueRefresh(Command.Status);
                }
            }

            // 顺带在后台 fetch，发现远程新提交后再静默刷新一次
            GitBackend.FetchIfStaleAsync(() =>
            {
                StatusIfChanged();

                // 即使文件状态没变化（状态刷新会静默返回），界面也需要据此更新「远程有新提交」的提示
                GitEvents.RaiseCommandOutputReceived("Fetch Command Completed");
            });
        }

        #endregion

        #region 用户

        /// <summary>读取 git 配置中的当前用户（在主线程的下一次编辑器更新时执行）。</summary>
        public static void GetCurrentUser()
        {
            EditorApplication.update += RunUserListCommandOnMainThread;
        }

        private static void RunUserListCommandOnMainThread()
        {
            // 只执行一次
            EditorApplication.update -= RunUserListCommandOnMainThread;

            CLIUser user = GitBackend.GetCurrentUser();
            DataManager.UpdateUserList(new List<CLIUser> { user });
            DataManager.UpdateCurrentUser(user);
        }

        #endregion

        #region 提交 / 同步 / 还原

        /// <summary>拉取远程更新。</summary>
        public static void Pull()
        {
            EnqueueCommand(Command.Pull, progress =>
            {
                progress("正在拉取远程更新…");
                bool headChanged;
                string error = GitBackend.Pull(out headChanged);
                if (headChanged) RefreshAssetsLater();
                return error;
            });
        }

        /// <summary>暂存并提交全部改动（不推送）。</summary>
        /// <param name="message">提交信息</param>
        public static void CommitAll(string message)
        {
            if (!CheckMessage(message)) return;
            EnqueueCommand(Command.Commit, progress =>
            {
                progress("正在提交…");
                return GitBackend.CommitAll(message);
            });
        }

        /// <summary>只提交指定文件（不推送）。</summary>
        /// <param name="message">提交信息</param>
        /// <param name="files">文件路径（相对仓库根目录）</param>
        public static void Commit(string message, params string[] files)
        {
            if (!CheckMessage(message)) return;
            EnqueueCommand(Command.Commit, progress =>
            {
                progress("正在提交…");
                return GitBackend.CommitFiles(message, files);
            });
        }

        /// <summary>推送当前分支。</summary>
        public static void Push()
        {
            EnqueueCommand(Command.Push, progress =>
            {
                progress("正在推送…");
                return GitBackend.Push();
            });
        }

        /// <summary>同步：提交 → 拉取 → 推送。</summary>
        /// <param name="message">提交信息</param>
        /// <param name="files">文件路径（相对仓库根目录）；为空时提交全部改动</param>
        public static void Sync(string message, params string[] files)
        {
            if (string.IsNullOrEmpty(message))
            {
                GitLogger.LogWarning("Commit Message empty!");
                message = "Commit Message empty!";
            }

            EnqueueCommand(Command.Sync, progress =>
            {
                bool headChanged;
                string error = GitBackend.Sync(message, files, progress, out headChanged);
                if (headChanged) RefreshAssetsLater();
                return error;
            });
        }

        /// <summary>同步全部改动。</summary>
        /// <param name="message">提交信息</param>
        public static void SyncAll(string message) => Sync(message);

        /// <summary>还原指定文件到最后一次提交的状态。</summary>
        /// <param name="callback">还原完成后的回调（在后台线程触发）</param>
        /// <param name="files">要还原的文件路径</param>
        public static void Revert(Callback callback = null, params string[] files)
        {
            EnqueueCommand(Command.Revert, progress =>
            {
                progress("正在还原…");
                return GitBackend.RevertFiles(files);
            }, callback);
        }

        private static bool CheckMessage(string message)
        {
            if (!string.IsNullOrEmpty(message)) return true;

            GitLogger.LogWarning("Commit Message empty!");
            return false;
        }

        #endregion

        #region 文件锁（git 本身不支持，保持空实现）

        /// <summary>原版用于刷新文件锁列表；纯 git 模式没有文件锁，保留空实现以兼容调用方。</summary>
        public static void LockList()
        {
        }

        /// <summary>返回被锁定的文件（纯 git 模式下始终为空）。</summary>
        public static Dictionary<string, string> GetLockedFiles()
        {
            return DataManager.GetLockList();
        }

        #endregion

        #region 命令执行

        /// <summary>
        /// 把命令放入队列，按顺序在线程池里依次执行。
        /// </summary>
        /// <param name="command">命令类型，决定完成时输出的「xxx Command Completed」文案</param>
        /// <param name="work">实际工作；参数是进度回调，返回 null 表示成功，否则为错误说明</param>
        /// <param name="callback">命令结束后的回调</param>
        private static void EnqueueCommand(Command command, Func<Action<string>, string> work,
            Callback callback = null)
        {
            // 命令结束后需要把 Status 排在后面执行
            isStatusQueuedAfterCommand = true;
            _commandQueue.EnqueueCommand(() => RunCommand(command, work, callback));
        }

        private static void RunCommand(Command command, Func<Action<string>, string> work, Callback callback)
        {
            Interlocked.Increment(ref busyCount);
            GitLogger.Log($"Running Command: {command}");

            bool failed = false;
            try
            {
                string error = work(text => GitEvents.RaiseCommandOutputReceived(text));
                if (error != null)
                {
                    failed = true;
                    ReportError(error);
                }
            }
            catch (Exception ex)
            {
                failed = true;
                ReportError($"执行 {command} 时出现异常：{ex.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref busyCount);
            }

            GitLogger.Log($"{command} Command Completed");
            GitEvents.RaiseCommandOutputReceived($"{command} Command Completed");

            callback?.Invoke();

            // 失败时界面不会自己刷新，这里补一次；成功时由界面的流程触发刷新（或此处兜底，指纹不变则静默）
            if (failed || command == Command.Sync || command == Command.Commit || command == Command.Push ||
                command == Command.Pull)
            {
                StatusIfChanged();
            }

            QueueRefresh(command);
        }

        /// <summary>
        /// 向用户报告错误：界面通过「"error":」识别失败并提示，详细原因写入 Unity 控制台。
        /// </summary>
        /// <param name="error">错误说明</param>
        private static void ReportError(string error)
        {
            LogErrorOnMainThread($"[Git] {error}");

            string escaped = error.Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\r", " ").Replace("\n", " ");
            GitEvents.RaiseCommandOutputReceived($"{{\"error\":\"{escaped}\"}}");
        }

        /// <summary>拉取到新提交后，在主线程刷新资源数据库，让 Unity 识别磁盘上的变化。</summary>
        private static void RefreshAssetsLater()
        {
            EditorApplication.delayCall += AssetDatabase.Refresh;
        }

        /// <summary>后台线程不能直接调 Unity API，把错误日志交回主线程输出。</summary>
        /// <param name="message">要写入控制台的错误文本</param>
        private static void LogErrorOnMainThread(string message)
        {
            EditorApplication.delayCall += () => Debug.LogError(message);
        }

        #endregion

        #region 刷新队列

        // 命令结束后排队通知界面刷新，避免多次刷新互相重叠
        private static void QueueRefresh(Command command)
        {
            lock (refreshQueue)
            {
                refreshQueue.Enqueue(() =>
                {
                    EditorApplication.delayCall += () =>
                    {
                        if (command == Command.Status)
                        {
                            GitEvents.RaiseRefreshTreeWindow();
                        }
                    };
                });

                if (!isRefreshing)
                {
                    ProcessNextRefresh();
                }
            }
        }

        // 依次执行刷新动作，两次之间留出延迟（调用方需已持有 refreshQueue 锁，或位于主线程延迟回调中）
        private static void ProcessNextRefresh()
        {
            Action nextRefresh;
            lock (refreshQueue)
            {
                if (refreshQueue.Count == 0)
                {
                    isRefreshing = false;
                    return;
                }

                isRefreshing = true;
                nextRefresh = refreshQueue.Dequeue();
            }

            nextRefresh?.Invoke();

            EditorApplication.delayCall += () =>
            {
                lock (refreshQueue)
                {
                    isRefreshing = false;
                }

                ProcessNextRefresh();
            };
        }

        #endregion
    }
}
