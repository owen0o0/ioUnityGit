using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IoUnityGit.Constants;
using IoUnityGit.Wrapper;
using UnityEditor;
using UnityEngine;

namespace IoUnityGit.Editor
{
    /// <summary>
    /// 仓库设置窗口：初始化仓库、用户信息、远程地址、访问凭据与连接测试。
    /// 使用 IMGUI 实现；耗时的 git 操作放在后台线程，结果在主线程回写界面。
    /// </summary>
    public class IoUnityGitSettingsWindow : EditorWindow
    {
        // 环境状态
        private bool gitInstalled;
        private bool isRepository;
        private string repoRoot = string.Empty;
        private string currentBranch = string.Empty;

        // 初始化选项
        private string initBranch = "main";
        private bool createGitignore = true;
        private bool createGitattributes = true;
        private bool createEditorconfig;

        // 用户信息
        private string userName = string.Empty;
        private string userEmail = string.Empty;
        private ConfigSource userNameSource;
        private ConfigSource userEmailSource;

        // 远程与凭据
        private string remoteUrl = string.Empty;
        private string credUser = string.Empty;
        private string credToken = string.Empty;

        // 后台任务与结果提示
        private Task<SetupResult> runningTask;
        private Action<SetupResult> onTaskDone;
        private string busyText = string.Empty;
        private SetupResult lastResult;

        // .gitignore 编辑
        private string gitignoreText = string.Empty;
        private string gitignoreOriginal = string.Empty;
        private bool gitignoreFoldout;
        private Vector2 gitignoreScroll;

        // 已保存凭据的检测结果（令牌本身不会读出来）
        private Task<(bool found, string user)> credTask;
        private string credStatus = string.Empty;

        private Vector2 scroll;

        /// <summary>打开设置窗口。</summary>
        [MenuItem("Window/ioUnityGit Settings")]
        public static void ShowWindow()
        {
            var window = GetWindow<IoUnityGitSettingsWindow>(true, "ioUnityGit 设置");
            window.minSize = new Vector2(480, 780);
            window.Show();
        }

        private void OnEnable()
        {
            Reload();
        }

        /// <summary>重新读取环境与各项配置（主线程调用，命令都很快）。</summary>
        private void Reload()
        {
            gitInstalled = GitChecker.IsGitInstalled();
            isRepository = gitInstalled && GitSetup.IsRepository();
            repoRoot = CLIConstants.WorkingDirectory;

            if (!isRepository) return;

            currentBranch = GitSetup.GetCurrentBranch();
            ReloadUser();
            remoteUrl = GitSetup.GetOriginUrl();
            credUser = GitSetup.GuessCredentialUser(remoteUrl);
            gitignoreText = gitignoreOriginal = GitSetup.ReadGitignore();
            CheckSavedCredential();
        }

        /// <summary>重新读取提交者信息及其来源（自动获取 / 自定义）。</summary>
        private void ReloadUser()
        {
            userName = GitSetup.GetConfig("user.name");
            userEmail = GitSetup.GetConfig("user.email");
            userNameSource = GitSetup.GetConfigSource("user.name");
            userEmailSource = GitSetup.GetConfigSource("user.email");
        }

        /// <summary>把配置来源转成界面上的说明文字。</summary>
        /// <param name="source">配置来源</param>
        /// <returns>说明文字</returns>
        private static string DescribeSource(ConfigSource source)
        {
            switch (source)
            {
                case ConfigSource.Local: return "自定义（仅当前仓库）";
                case ConfigSource.Global: return "自动获取（全局 Git 配置）";
                case ConfigSource.System: return "自动获取（系统 Git 配置）";
                case ConfigSource.Other: return "自动获取（环境变量等）";
                default: return "未设置，提交会失败，请填写";
            }
        }

        /// <summary>在后台查询凭据助手里是否已保存该主机的凭据，结果显示在「访问凭据」区域。</summary>
        private void CheckSavedCredential()
        {
            string url = remoteUrl;
            credStatus = "正在检测已保存的凭据…";
            credTask = Task.Run(() =>
            {
                bool found = GitSetup.TryGetSavedCredential(url, out string user);
                return (found, user);
            });
        }

        /// <summary>把一个耗时的设置操作放到后台线程执行。</summary>
        /// <param name="text">执行期间显示的说明</param>
        /// <param name="job">后台执行的操作</param>
        /// <param name="done">完成后在主线程调用，可为 null</param>
        private void RunAsync(string text, Func<SetupResult> job, Action<SetupResult> done = null)
        {
            busyText = text;
            lastResult = null;
            onTaskDone = done;
            runningTask = Task.Run(job);
        }

        /// <summary>
        /// 每秒约 10 次：检查后台任务是否完成并刷新界面。
        /// 状态变化放在 OnGUI 之外处理，避免同一帧内 Layout 与 Repaint 的控件数量不一致。
        /// </summary>
        private void OnInspectorUpdate()
        {
            if (credTask != null && credTask.IsCompleted)
            {
                if (credTask.IsFaulted)
                {
                    credStatus = "无法检测已保存的凭据。";
                }
                else if (credTask.Result.found)
                {
                    credStatus = $"已保存凭据（用户名：{credTask.Result.user}）。出于安全，令牌不会显示。";
                    if (!string.IsNullOrEmpty(credTask.Result.user)) credUser = credTask.Result.user;
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(remoteUrl))
                        credStatus = "尚未设置远程地址。";
                    else if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out Uri uri) && uri.Scheme.StartsWith("http"))
                        credStatus = "未检测到已保存的凭据。";
                    else
                        credStatus = "当前不是 http(s) 地址，无需保存令牌。";
                }

                credTask = null;
                Repaint();
            }

            if (runningTask == null) return;

            if (runningTask.IsCompleted)
            {
                SetupResult result = runningTask.IsFaulted
                    ? SetupResult.Fail(runningTask.Exception?.GetBaseException().Message ?? "未知错误")
                    : runningTask.Result;
                Action<SetupResult> callback = onTaskDone;
                runningTask = null;
                onTaskDone = null;
                lastResult = result;
                callback?.Invoke(result);
            }

            Repaint();
        }

        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.Space(6);

            DrawStatus();
            DrawUpdate();

            using (new EditorGUI.DisabledScope(runningTask != null))
            {
                if (gitInstalled && !isRepository) DrawInit();
                if (gitInstalled && isRepository)
                {
                    DrawUser();
                    DrawRemote();
                    DrawCredential();
                    DrawGitignore();
                    DrawRepoFiles();
                }
            }

            EditorGUILayout.Space(8);
            DrawResult();
            EditorGUILayout.EndScrollView();
            DrawFooter();
        }

        /// <summary>插件更新：显示当前版本、检查结果，以及检查 / 更新按钮。</summary>
        private static void DrawUpdate()
        {
            EditorGUILayout.LabelField("插件更新", EditorStyles.boldLabel);
            string current = string.IsNullOrEmpty(IoUnityGitInfo.Version) ? "未知" : IoUnityGitInfo.Version;
            EditorGUILayout.LabelField("当前版本", current);

            string latest = IoUnityGitUpdater.IsChecking
                ? "正在检查…"
                : string.IsNullOrEmpty(IoUnityGitUpdater.LatestVersion)
                    ? "尚未检查到"
                    : IoUnityGitUpdater.LatestVersion;
            EditorGUILayout.LabelField("最新版本", latest);

            if (!string.IsNullOrEmpty(IoUnityGitUpdater.LastError))
                EditorGUILayout.HelpBox(IoUnityGitUpdater.LastError, MessageType.Warning);
            else if (IoUnityGitUpdater.HasUpdate && !IoUnityGitUpdater.CanAutoUpdate)
                EditorGUILayout.HelpBox("发现新版本。当前是本地安装，请手动更新，避免覆盖本地文件。", MessageType.Info);
            else if (IoUnityGitUpdater.HasUpdate)
                EditorGUILayout.HelpBox($"发现新版本 {IoUnityGitUpdater.LatestVersion}。", MessageType.Info);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(IoUnityGitUpdater.IsChecking || IoUnityGitUpdater.IsUpdating))
                {
                    if (GUILayout.Button("检查更新")) IoUnityGitUpdater.CheckForUpdate(true);
                }

                using (new EditorGUI.DisabledScope(!IoUnityGitUpdater.HasUpdate || IoUnityGitUpdater.IsUpdating))
                {
                    string label = IoUnityGitUpdater.IsUpdating ? "正在更新…" : "更新到最新版本";
                    if (GUILayout.Button(label)) IoUnityGitUpdater.UpdateToLatest();
                }
            }

            EditorGUILayout.Space(8);
        }

        /// <summary>窗口右下角：版本号与版权信息，点击打开项目主页。</summary>
        private static void DrawFooter()
        {
            var style = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleRight,
                fontSize = 10,
                normal = { textColor = new Color(0.55f, 0.55f, 0.55f, 1f) }
            };
            Rect rect = GUILayoutUtility.GetRect(new GUIContent(IoUnityGitInfo.FooterText, IoUnityGitInfo.FooterTooltip),
                style, GUILayout.ExpandWidth(true));
            GUI.Label(rect, new GUIContent(IoUnityGitInfo.FooterText, IoUnityGitInfo.FooterTooltip), style);
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
            if (Event.current.type == EventType.MouseDown && rect.Contains(Event.current.mousePosition))
            {
                IoUnityGitInfo.OpenHome();
                Event.current.Use();
            }
        }

        /// <summary>顶部状态：git 版本、仓库位置、当前分支。</summary>
        private void DrawStatus()
        {
            EditorGUILayout.LabelField("状态", EditorStyles.boldLabel);
            if (!gitInstalled)
            {
                EditorGUILayout.HelpBox("未检测到 Git，请先安装 Git 并确保其在系统 PATH 中，然后重新打开本窗口。",
                    MessageType.Error);
                if (GUILayout.Button("重新检测")) Reload();
                return;
            }

            EditorGUILayout.LabelField("Git", GitRunner.GitVersion ?? string.Empty);
            EditorGUILayout.LabelField("仓库", isRepository ? repoRoot : "尚未初始化");
            if (isRepository && !string.IsNullOrEmpty(currentBranch))
            {
                EditorGUILayout.LabelField("当前分支", currentBranch);
            }
        }

        /// <summary>未初始化时显示：初始化仓库。</summary>
        private void DrawInit()
        {
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("初始化仓库", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox($"将在 Unity 项目目录创建 Git 仓库：\n{CLIConstants.ProjectDirectory}",
                MessageType.Info);
            initBranch = EditorGUILayout.TextField("初始分支名", initBranch);
            createGitignore = EditorGUILayout.ToggleLeft("生成 Unity 版 .gitignore（已存在则不覆盖）", createGitignore);
            createGitattributes = EditorGUILayout.ToggleLeft("生成 .gitattributes（统一 LF 换行，已存在则不覆盖）", createGitattributes);
            createEditorconfig = EditorGUILayout.ToggleLeft("生成 .editorconfig（编码与缩进，已存在则不覆盖）", createEditorconfig);

            if (GUILayout.Button("初始化仓库", GUILayout.Height(28)))
            {
                string branch = initBranch;
                bool ignore = createGitignore;
                bool attributes = createGitattributes;
                bool editorconfig = createEditorconfig;
                RunAsync("正在初始化仓库…", () => GitSetup.InitRepository(branch, ignore, attributes, editorconfig), result =>
                {
                    Reload();
                    if (result.Success)
                    {
                        // 通知主窗口重新检测，立刻进入改动列表
                        PluginInitializer.TryAgainConnection();
                    }
                });
            }
        }

        /// <summary>提交者信息 user.name / user.email（仓库级）。</summary>
        private void DrawUser()
        {
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("提交者信息", EditorStyles.boldLabel);
            userName = EditorGUILayout.TextField("用户名", userName);
            userEmail = EditorGUILayout.TextField("邮箱", userEmail);

            // 来源缩进到与输入框对齐；两项来源相同时合并成一行，减少视觉噪音
            if (userNameSource == userEmailSource)
            {
                DrawSourceLabel("来源：", userNameSource);
            }
            else
            {
                DrawSourceLabel("用户名：", userNameSource);
                DrawSourceLabel("邮箱：", userEmailSource);
            }

            var hintStyle = new GUIStyle(EditorStyles.miniLabel) { wordWrap = true };
            hintStyle.normal.textColor = new Color(0.6f, 0.6f, 0.6f);
            EditorGUILayout.LabelField("默认自动读取 Git 全局配置；修改并保存即为本仓库自定义，清空后保存可恢复自动获取。", hintStyle);
            EditorGUILayout.Space(2);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("保存"))
                {
                    string name = userName;
                    string email = userEmail;
                    RunAsync("正在保存…", () =>
                    {
                        string error = SaveUserKey("user.name", name) ?? SaveUserKey("user.email", email);
                        return error == null ? SetupResult.Ok("已保存提交者信息。") : SetupResult.Fail(error);
                    }, _ => ReloadUser());
                }

                bool hasCustom = userNameSource == ConfigSource.Local || userEmailSource == ConfigSource.Local;
                using (new EditorGUI.DisabledScope(!hasCustom))
                {
                    if (GUILayout.Button("恢复自动获取"))
                    {
                        RunAsync("正在恢复…", () =>
                        {
                            string error = GitSetup.SetLocalConfig("user.name", string.Empty) ??
                                           GitSetup.SetLocalConfig("user.email", string.Empty);
                            return error == null ? SetupResult.Ok("已恢复为自动获取。") : SetupResult.Fail(error);
                        }, _ => ReloadUser());
                    }
                }
            }
        }

        /// <summary>在输入框下方显示该配置项的来源，左侧缩进到与输入框对齐。</summary>
        /// <param name="prefix">前缀，如「来源：」</param>
        /// <param name="source">配置来源</param>
        private static void DrawSourceLabel(string prefix, ConfigSource source)
        {
            // 自定义用橙色提醒，未设置用红色，自动获取保持灰色
            var style = new GUIStyle(EditorStyles.miniLabel);
            style.normal.textColor = source == ConfigSource.Local ? new Color(0.95f, 0.65f, 0.2f)
                : source == ConfigSource.NotSet ? new Color(0.9f, 0.35f, 0.3f)
                : new Color(0.6f, 0.6f, 0.6f);

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(EditorGUIUtility.labelWidth + 4);
                EditorGUILayout.LabelField(prefix + DescribeSource(source), style);
            }
        }

        /// <summary>保存一项提交者配置；值与自动获取的结果相同时不写入，避免无意间变成「自定义」。</summary>
        /// <param name="key">配置名，user.name 或 user.email</param>
        /// <param name="value">输入框中的值</param>
        /// <returns>失败原因；成功返回 null</returns>
        private static string SaveUserKey(string key, string value)
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (GitSetup.GetConfigSource(key) != ConfigSource.Local && trimmed == GitSetup.GetConfig(key)) return null;
            return GitSetup.SetLocalConfig(key, trimmed);
        }

        /// <summary>远程仓库地址 origin，以及连接测试。</summary>
        private void DrawRemote()
        {
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("远程仓库", EditorStyles.boldLabel);
            remoteUrl = EditorGUILayout.TextField("地址（origin）", remoteUrl);
            EditorGUILayout.LabelField(
                "示例：https://github.com/用户名/仓库.git  或  git@github.com:用户名/仓库.git",
                EditorStyles.miniLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("保存地址"))
                {
                    string url = remoteUrl;
                    RunAsync("正在保存…", () => GitSetup.SetOriginUrl(url), _ =>
                    {
                        CLIWrapper.Status();
                        CheckSavedCredential();
                    });
                }

                if (GUILayout.Button("测试连接"))
                {
                    string url = remoteUrl;
                    RunAsync("正在连接远程仓库…", () => GitSetup.TestConnection(url));
                }
            }
        }

        /// <summary>HTTPS 访问凭据：保存到系统凭据管理器。</summary>
        private void DrawCredential()
        {
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("访问凭据（HTTPS）", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "GitHub / Gitee 等已不支持账号密码，请填写访问令牌（Personal Access Token）。\n" +
                "令牌保存在系统凭据管理器中，不会写入项目文件。使用 SSH 地址时无需填写，请配置 SSH 密钥。",
                MessageType.None);
            if (!string.IsNullOrEmpty(credStatus)) EditorGUILayout.LabelField(credStatus, EditorStyles.miniLabel);
            credUser = EditorGUILayout.TextField("用户名", credUser);
            credToken = EditorGUILayout.PasswordField("令牌（新）", credToken);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("保存凭据"))
                {
                    string url = remoteUrl;
                    string user = credUser;
                    string token = credToken;
                    RunAsync("正在保存凭据…", () => GitSetup.SaveCredential(url, user, token), result =>
                    {
                        // 保存成功后不再在界面上保留令牌明文
                        if (result.Success) credToken = string.Empty;
                        CheckSavedCredential();
                    });
                }

                if (GUILayout.Button("清除凭据"))
                {
                    string url = remoteUrl;
                    string user = credUser;
                    RunAsync("正在清除凭据…", () => GitSetup.ClearCredential(url, user), _ => CheckSavedCredential());
                }
            }
        }

        /// <summary>.gitignore 编辑器：可直接修改并保存，也可以插入 Unity 模板。</summary>
        private void DrawGitignore()
        {
            EditorGUILayout.Space(10);
            gitignoreFoldout = EditorGUILayout.Foldout(gitignoreFoldout,
                File.Exists(GitSetup.GitignorePath) ? "忽略文件（.gitignore）" : "忽略文件（.gitignore，尚未创建）", true,
                EditorStyles.foldoutHeader);
            if (!gitignoreFoldout) return;

            gitignoreScroll = EditorGUILayout.BeginScrollView(gitignoreScroll, GUILayout.Height(180));
            gitignoreText = EditorGUILayout.TextArea(gitignoreText, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();

            bool dirty = gitignoreText != gitignoreOriginal;
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!dirty))
                {
                    if (GUILayout.Button("保存"))
                    {
                        string text = gitignoreText;
                        RunAsync("正在保存…", () => GitSetup.WriteGitignore(text), result =>
                        {
                            if (!result.Success) return;
                            gitignoreOriginal = text.Replace("\r\n", "\n");
                            CLIWrapper.Status();
                        });
                    }

                    if (GUILayout.Button("撤销修改")) gitignoreText = gitignoreOriginal;
                }

                if (GUILayout.Button("追加 Unity 模板"))
                {
                    // 只追加还没有的行，避免重复；已有内容保持不动
                    var existing = new HashSet<string>(gitignoreText.Replace("\r\n", "\n").Split('\n'));
                    var missing = GitSetup.UnityGitignoreTemplate.Split('\n')
                        .Where(line => line.Length == 0 || !existing.Contains(line)).ToList();
                    string addition = string.Join("\n", missing).Trim('\n');
                    if (addition.Length > 0)
                    {
                        gitignoreText = (gitignoreText.TrimEnd('\n') + "\n\n" + addition + "\n").TrimStart('\n');
                    }
                }
            }
        }

        /// <summary>仓库配置文件：.gitattributes / .editorconfig，只提供创建按钮，不提供编辑。</summary>
        private void DrawRepoFiles()
        {
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("仓库配置文件", EditorStyles.boldLabel);
            DrawRepoFileRow(".gitattributes", "统一 LF 换行，二进制资源不转换", GitSetup.GitattributesTemplate);
            DrawRepoFileRow(".editorconfig", "编码与缩进约定", GitSetup.EditorconfigTemplate);
        }

        /// <summary>绘制一行：文件名与说明 + 创建按钮（文件已存在时按钮禁用）。</summary>
        /// <param name="fileName">文件名</param>
        /// <param name="description">一句话说明</param>
        /// <param name="template">创建时写入的模板内容</param>
        private void DrawRepoFileRow(string fileName, string description, string template)
        {
            bool exists = File.Exists(GitSetup.RepoFilePath(fileName));
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"{fileName}  {description}", EditorStyles.miniLabel);
                using (new EditorGUI.DisabledScope(exists))
                {
                    if (GUILayout.Button(exists ? "已存在" : "创建", GUILayout.Width(70)))
                    {
                        RunAsync($"正在创建 {fileName}…", () => GitSetup.CreateRepoFile(fileName, template),
                            _ => CLIWrapper.Status());
                    }
                }
            }
        }

        /// <summary>底部：执行中提示或上一次操作的结果。</summary>
        private void DrawResult()
        {
            if (runningTask != null)
            {
                EditorGUILayout.HelpBox(busyText, MessageType.Info);
            }
            else if (lastResult != null)
            {
                EditorGUILayout.HelpBox(lastResult.Message,
                    lastResult.Success ? MessageType.Info : MessageType.Error);
            }
        }
    }
}
