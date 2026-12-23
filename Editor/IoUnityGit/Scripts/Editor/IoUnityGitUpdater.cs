using System;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using UnityEngine.Networking;

namespace IoUnityGit.Editor
{
    /// <summary>
    /// 插件版本更新：从 GitHub 读取最新版本号，发现新版本时通知界面；
    /// 通过 git URL 安装的项目可以一键更新，嵌入式安装只提示、不覆盖本地文件。
    /// </summary>
    [InitializeOnLoad]
    public static class IoUnityGitUpdater
    {
        /// <summary>更新状态发生变化（检查完成、开始更新、更新失败）时触发，界面据此刷新提示。</summary>
        public static event Action Changed;

        /// <summary>GitHub 上 package.json 的原始地址，用于读取最新版本号。</summary>
        private const string LatestVersionUrl =
            "https://raw.githubusercontent.com/owen0o0/ioUnityGit/main/package.json";

        /// <summary>通过 Package Manager 安装时使用的 git 地址。</summary>
        private const string GitUrl = "https://github.com/owen0o0/ioUnityGit.git";

        private const string PrefLastCheck = "IoUnityGit.LastUpdateCheckUtc";
        private const string PrefLatestVersion = "IoUnityGit.LatestVersion";

        // 自动检查的最小间隔，避免每次打开编辑器都访问网络
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

        private static readonly Regex VersionRegex =
            new Regex("\"version\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant);

        private static UnityWebRequest versionRequest;
        private static AddRequest addRequest;

        /// <summary>GitHub 上的最新版本号；还没检查到时为空字符串。</summary>
        public static string LatestVersion { get; private set; } = string.Empty;

        /// <summary>最近一次检查失败的原因；成功或尚未检查时为空字符串。</summary>
        public static string LastError { get; private set; } = string.Empty;

        /// <summary>是否正在检查更新。</summary>
        public static bool IsChecking => versionRequest != null;

        /// <summary>是否正在通过 Package Manager 更新。</summary>
        public static bool IsUpdating => addRequest != null;

        /// <summary>是否发现了比当前安装版本更新的版本。</summary>
        public static bool HasUpdate => IsNewer(LatestVersion, IoUnityGitInfo.Version);

        /// <summary>当前安装是否允许一键更新（只有通过 git URL 安装时才允许）。</summary>
        public static bool CanAutoUpdate
        {
            get
            {
                UnityEditor.PackageManager.PackageInfo info =
                    UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(IoUnityGitUpdater).Assembly);
                return info != null && info.source == PackageSource.Git;
            }
        }

        static IoUnityGitUpdater()
        {
            LatestVersion = EditorPrefs.GetString(PrefLatestVersion, string.Empty);
            // 等编辑器启动完成后再检查，避免拖慢启动
            EditorApplication.delayCall += () => CheckForUpdate(false);
        }

        /// <summary>检查 GitHub 上的最新版本。</summary>
        /// <param name="force">true 表示忽略检查间隔，立即检查（用户手动点击时使用）</param>
        public static void CheckForUpdate(bool force)
        {
            if (versionRequest != null || Application.isBatchMode) return;
            if (!force && !IsCheckDue()) return;

            LastError = string.Empty;
            versionRequest = UnityWebRequest.Get(LatestVersionUrl);
            versionRequest.timeout = 15;
            versionRequest.SetRequestHeader("User-Agent", "ioUnityGit");
            versionRequest.SendWebRequest();
            EditorApplication.update += PollVersionRequest;
            RaiseChanged();
        }

        /// <summary>把插件更新到已检测到的最新版本。仅对通过 git URL 安装的项目有效。</summary>
        public static void UpdateToLatest()
        {
            if (IsUpdating || !HasUpdate) return;

            if (!CanAutoUpdate)
            {
                EditorUtility.DisplayDialog("无法自动更新",
                    "当前插件是嵌入或本地安装，自动更新会覆盖本地文件。\n请手动替换插件目录，或改用 git URL 安装后再更新。",
                    "知道了");
                return;
            }

            string target = LatestVersion;
            if (!EditorUtility.DisplayDialog("更新 ioUnityGit",
                    $"将把插件更新到 {target}。\n更新完成后 Unity 会重新编译脚本。",
                    "更新", "取消"))
            {
                return;
            }

            try
            {
                // 带上版本标签，锁定到检测到的那一版，而不是始终跟随 main
                addRequest = Client.Add(GitUrl + "#" + target);
                EditorApplication.update += PollUpdate;
                RaiseChanged();
            }
            catch (Exception ex)
            {
                addRequest = null;
                LastError = "无法开始更新：" + ex.Message;
                RaiseChanged();
            }
        }

        /// <summary>轮询版本检查请求，完成后记下最新版本号。</summary>
        private static void PollVersionRequest()
        {
            if (versionRequest == null || !versionRequest.isDone) return;

            EditorApplication.update -= PollVersionRequest;
            UnityWebRequest finished = versionRequest;
            versionRequest = null;

            bool ok = finished.result == UnityWebRequest.Result.Success;
            string json = ok ? finished.downloadHandler.text : null;
            finished.Dispose();

            Match match = ok ? VersionRegex.Match(json ?? string.Empty) : Match.Empty;
            if (match.Success)
            {
                LatestVersion = match.Groups[1].Value.Trim();
                LastError = string.Empty;
                EditorPrefs.SetString(PrefLatestVersion, LatestVersion);
                EditorPrefs.SetString(PrefLastCheck, DateTime.UtcNow.ToString("o"));
            }
            else
            {
                LastError = "检查更新失败，请确认网络可以访问 GitHub。";
            }

            RaiseChanged();
        }

        /// <summary>轮询 Package Manager 的更新请求，完成后提示结果。</summary>
        private static void PollUpdate()
        {
            if (addRequest == null || !addRequest.IsCompleted) return;

            EditorApplication.update -= PollUpdate;
            AddRequest finished = addRequest;
            addRequest = null;

            if (finished.Status == StatusCode.Success)
            {
                Debug.Log($"[ioUnityGit] 已更新到 {finished.Result.version}。");
            }
            else
            {
                string message = finished.Error != null ? finished.Error.message : "未知错误";
                LastError = "更新失败：" + message;
                Debug.LogError("[ioUnityGit] " + LastError);
                EditorUtility.DisplayDialog("更新失败", LastError, "知道了");
            }

            RaiseChanged();
        }

        /// <summary>距离上次成功检查是否已超过间隔。</summary>
        /// <returns>需要重新检查时返回 true</returns>
        private static bool IsCheckDue()
        {
            string saved = EditorPrefs.GetString(PrefLastCheck, string.Empty);
            if (string.IsNullOrEmpty(saved)) return true;
            if (!DateTime.TryParse(saved, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime last))
                return true;
            return DateTime.UtcNow - last.ToUniversalTime() >= CheckInterval;
        }

        /// <summary>判断 candidate 是否比 current 更新。</summary>
        /// <param name="candidate">待比较的版本号</param>
        /// <param name="current">当前版本号</param>
        /// <returns>candidate 更新时返回 true；任一版本号无法解析时返回 false</returns>
        public static bool IsNewer(string candidate, string current)
        {
            if (!TryParseVersion(candidate, out int[] left)) return false;
            if (!TryParseVersion(current, out int[] right)) return false;

            int length = Math.Max(left.Length, right.Length);
            for (int i = 0; i < length; i++)
            {
                int a = i < left.Length ? left[i] : 0;
                int b = i < right.Length ? right[i] : 0;
                if (a != b) return a > b;
            }

            return false;
        }

        /// <summary>把「1.2.1」这类版本号解析成数字数组。</summary>
        /// <param name="text">版本号文本</param>
        /// <param name="parts">解析出的各段数字</param>
        /// <returns>解析成功返回 true</returns>
        private static bool TryParseVersion(string text, out int[] parts)
        {
            parts = null;
            if (string.IsNullOrEmpty(text)) return false;

            string[] tokens = text.Split('.');
            var numbers = new int[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
            {
                // 去掉可能的预发布后缀，只比较数字部分
                string token = tokens[i];
                int cut = token.IndexOfAny(new[] { '-', '+' });
                if (cut >= 0) token = token.Substring(0, cut);
                if (!int.TryParse(token, out numbers[i])) return false;
            }

            parts = numbers;
            return true;
        }

        /// <summary>通知界面刷新，并重绘已打开的相关窗口。</summary>
        private static void RaiseChanged()
        {
            Changed?.Invoke();
            foreach (IoUnityGitWindow window in Resources.FindObjectsOfTypeAll<IoUnityGitWindow>())
                window.Repaint();
            foreach (IoUnityGitSettingsWindow window in Resources.FindObjectsOfTypeAll<IoUnityGitSettingsWindow>())
                window.Repaint();
        }
    }
}
