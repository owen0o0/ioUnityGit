using System;
using System.Collections.Generic;
using System.Threading;
using IoUnityGit.Constants;
using IoUnityGit.Events;
using IoUnityGit.Logger;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace IoUnityGit.Wrapper
{
    /// <summary>
    /// 「连接」处理器。
    /// 没有外部进程或服务需要连接：
    /// 这里只检测 git 与仓库是否可用，成功即视为已连接，
    /// 并监听编辑器焦点 / 资源变化，自动（防抖后）刷新文件状态。
    /// </summary>
    public class ConnectCommandHandler
    {
        // 窗口重新获得焦点后，等待多久再刷新（秒）
        private const double FocusRefreshDelay = 0.5;

        // 项目资源发生变化后，等待多久再刷新（秒），合并连续的导入/保存事件
        private const double ProjectChangedRefreshDelay = 2.0;

        private Thread connectThread;
        private volatile bool isConnected;
        private double pendingStatusTime = -1;
        private string lastFailureReason;
        private bool wasApplicationActive;

        // 后台线程的检测结果通过队列交回主线程处理
        private static readonly Queue<Action> mainThreadActions = new Queue<Action>();
        private static readonly object queueLock = new object();

        /// <summary>开始连接：在后台线程检测 git 与仓库，结果交回主线程。</summary>
        public void StartConnect()
        {
            if (connectThread != null && connectThread.IsAlive)
                return;

            // 丢弃上一轮遗留的检测结果，避免重复处理
            lock (queueLock)
            {
                mainThreadActions.Clear();
            }

            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;

            connectThread = new Thread(RunConnectCheck) { IsBackground = true };
            connectThread.Start();
        }

        /// <summary>断开连接并取消所有监听。</summary>
        public void StopConnect()
        {
            isConnected = false;
            pendingStatusTime = -1;

            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.projectChanged -= OnProjectChanged;
        }

        /// <summary>当前是否处于已连接状态。</summary>
        public bool IsConnected()
        {
            return isConnected;
        }

        // 后台线程：检查 git 是否安装、当前项目是否在仓库内
        private void RunConnectCheck()
        {
            string failure = null;

            // 允许用户在 git init 或安装 git 之后点击「重试」立即生效
            GitRunner.ResetDetection();
            CLIConstants.ResetCache();
            GitBackend.InvalidateRepoCache();

            if (!GitRunner.IsGitAvailable())
            {
                failure = "未检测到 Git，请先安装 Git 并确保其在系统 PATH 中。";
            }
            else
            {
                string error;
                if (!GitBackend.IsInsideWorkTree(out error))
                {
                    failure = string.IsNullOrWhiteSpace(error)
                        ? "当前 Unity 项目不在 Git 仓库中，请先在项目根目录执行 git init。"
                        : $"当前 Unity 项目不是可用的 Git 仓库：{error}";
                }
            }

            bool ok = failure == null;

            // 周期性重连时同一原因只提示一次，避免刷屏
            if (!ok && failure != lastFailureReason)
            {
                Debug.LogWarning($"[Git] {failure}");
            }

            lastFailureReason = failure;

            lock (queueLock)
            {
                mainThreadActions.Enqueue(() => OnConnectResult(ok));
            }
        }

        // 主线程：根据检测结果更新状态，并发出与原版相同的「连接消息」
        private void OnConnectResult(bool ok)
        {
            if (ok)
            {
                isConnected = true;

                wasApplicationActive = InternalEditorUtility.isApplicationActive;

                EditorApplication.projectChanged -= OnProjectChanged;
                EditorApplication.projectChanged += OnProjectChanged;
            }
            else
            {
                isConnected = false;
            }

            GitEvents.RaiseMessageReceived(new ConnectMessage
            {
                id = Guid.NewGuid().ToString(),
                // "project opened" 会触发首次状态读取；其它类型会让界面显示「不是 Git 仓库」
                type = ok ? "project opened" : "no repository",
                files = new List<string>()
            });
        }

        private void OnProjectChanged()
        {
            ScheduleStatusRefresh(ProjectChangedRefreshDelay);
        }

        /// <summary>安排一次延迟刷新；已有更早的计划则保持不变。</summary>
        /// <param name="delaySeconds">延迟秒数</param>
        private void ScheduleStatusRefresh(double delaySeconds)
        {
            double target = EditorApplication.timeSinceStartup + delaySeconds;
            if (pendingStatusTime < 0 || target < pendingStatusTime)
            {
                pendingStatusTime = target;
            }
        }

        // 每个编辑器帧调用：处理后台线程的结果，并执行到期的防抖刷新
        private void OnEditorUpdate()
        {
            while (true)
            {
                Action action;
                lock (queueLock)
                {
                    if (mainThreadActions.Count == 0) break;
                    action = mainThreadActions.Dequeue();
                }

                action?.Invoke();
            }

            // 2021.3 没有 EditorApplication.focusChanged（2022.1 才加入），改为每帧检测 Unity 是否从后台回到前台
            bool isActive = InternalEditorUtility.isApplicationActive;
            if (isConnected && isActive && !wasApplicationActive)
            {
                ScheduleStatusRefresh(FocusRefreshDelay);
            }

            wasApplicationActive = isActive;

            if (!isConnected || pendingStatusTime < 0) return;
            if (EditorApplication.timeSinceStartup < pendingStatusTime) return;

            pendingStatusTime = -1;

            // 提交/同步期间由命令自己负责刷新；播放模式下不刷新
            if (CLIWrapper.IsBusy || GitEvents.inProgress || EditorApplication.isPlayingOrWillChangePlaymode)
                return;

            GitLogger.Log("自动刷新文件状态");
            CLIWrapper.StatusIfChanged();
        }
    }
}
