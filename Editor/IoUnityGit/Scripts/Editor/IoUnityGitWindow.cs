using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IoUnityGit.Constants;
using IoUnityGit.Events;
using IoUnityGit.Logger;
using IoUnityGit.Parser;
using IoUnityGit.Wrapper;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Unity.EditorCoroutines.Editor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace IoUnityGit.Editor
{
    /// <summary>
    /// IoUnityGitWindow is the main Unity EditorWindow class responsible for displaying and managing 
    /// the git source control interface inside the Unity Editor.
    /// 
    /// This class handles:
    /// - Displaying various UI states (connect, reconnect, connected, try again).
    /// - Initializing and rendering a dynamic TreeView that reflects project file changes.
    /// - Tracking file states such as added, modified, deleted, and conflicts using git status output.
    /// - Enabling commit and revert actions with real-time feedback from git.
    /// - Showing live progress, error messages, and spinner animations for asynchronous operations.
    /// - Managing UI state transitions based on connection and command statuses.
    /// 
    /// It also includes optimistic UI updates, conflict resolution prompts, and handles visual elements
    /// such as commit message fields, labels, and icon coloring based on file status.
    /// 
    /// Requires git to be installed and the project to be inside a git repository.
    /// </summary>
    public class IoUnityGitWindow : EditorWindow
    {
        [SerializeField] private VisualTreeAsset m_VisualTreeAsset = default;

        private VisualElement connectGitView;
        private VisualElement checkingProjectStatusView;
        private VisualElement connectTryAgainView;
        private VisualElement connectedView;
        private VisualElement reconnectView;
        private VisualElement playModeView;
        private VisualElement root;

        // 树形数据的根节点列表（Unity 2021 中 UIElements.TreeView 为 internal，改用 ListView + 扁平化列表模拟树）
        private List<ProjectData> treeViewItems = new List<ProjectData>();
        // 按先序遍历展开后的扁平列表，作为 ListView 的数据源
        private List<ProjectData> flatTreeItems = new List<ProjectData>();
        private ProjectData projectRoot; // Root of the project data tree
        private ListView treeView;
        private TextField commitSummaryField; // 提交摘要（必填）
        private TextField commitDescriptionField; // 提交描述（可选）

        // 已折叠的文件夹（按 ProjectData.Path 记录），界面刷新重建后仍保持折叠
        private readonly HashSet<string> collapsedPaths = new HashSet<string>();
        private Label changesLabel;
        private Label emptyTreeDescriptionLabel;
        private Label onlyMetafilesDescriptionLabel;
        private Label noticeLable;
        private Label conflictLable;
        private Label editWarningLabel;
        private Button connectedOpenFolderButton;
        private Button commitButton;
        private Button revertButton;
        private Button pushButton;
        private Button pullButton;
        private Label syncHintLabel;

        // 待推送的提交数：-1 没有远程，0 没有待推送，大于 0 为待推送数量。
        // 放在窗口实例上，界面重建后可以立即显示上一次的结果，不会闪烁
        private int unpushedCount;

        // 远程有、本地还没拉取的提交数（对比上次 fetch 的结果）
        private int behindCount;

        // 统计正在进行中；期间又来了新的刷新请求时，等本次结束后再统计一次，避免显示过期的数字
        private bool syncStateRefreshing;
        private bool syncStateRefreshPending;
        // 后台结果交回主线程；用 update 泵送，避免 Unity 失焦时 delayCall 不执行
        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private Button allButton;
        private Button noneButton;
        private Button refreshButton;
        private VisualElement refreshButtonIcon;
        private Button disconnectButton;
        private Button helpConnectedWinButton;
        private Button spinnerImg;
        private VisualElement loadingImg;
        private VisualElement refreshImg;
        private Label processingTextLabel;

        //  Connect to Git window
        private Label descriptionConnectWin;
        private Button connectToGit;
        private Button helpConeectWindButton;

        //  Try again Git window
        private Label descriptionTryAgainWin;
        private Button openFolderButton;
        private Button tryAgainButton;
        private Button helpTryAgainWindowButton;

        //  Pause window
        private Button reconnectButton;

        // Global paths
        private string projectPath; // Absolute path to the Unity project root
        private const string assetsFolderName = "Assets";

        /// <summary>文件树图标缓存，路径 → 贴图。</summary>
        private readonly Dictionary<string, Texture2D> fileIconCache =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        /// <summary>已连接界面的按钮是否已经绑定，避免每次刷新重复叠加回调。</summary>
        private bool connectedUiBound;

        /// <summary>文件树的 makeItem / bindItem 是否已经设置。</summary>
        private bool treeViewBound;

        /// <summary>上一次建树时的状态指纹；没变化时跳过重建，避免重复刷新把树拆掉再装一遍。</summary>
        private string lastTreeSignature;

        /// <summary>上一次统计出的改动数量文案，跳过建树时直接复用。</summary>
        private string lastChangesLabelText;

        /// <summary>上一次是否只显示「仅 meta 改动」说明。</summary>
        private bool lastOnlyMetaVisible;

        /// <summary>上一次是否显示空树提示。</summary>
        private bool lastEmptyTreeVisible;
        private const string helpUrl = "https://git-scm.com/doc";

        private const string noProjectErrorDescription =
            "未检测到可用的 Git 仓库。\n\n请确认已安装 Git，然后点击「初始化仓库」创建仓库并设置远程地址；\n如果已手动 git init，点击「重新检测」即可。";

        private const string validatingDescription =
            "未检测到 Git。\n\n请先安装 Git 并确保其在系统 PATH 中。";

        // Now count unique files from the merged dictionary
        private HashSet<string> processedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool inProcess = false; // Flag to check is if some commit/revert is in process
        private bool hasConflict = false; // Flag to check is if some conflict
        private bool hasMetaFile = false; // Flag to check if there is meta file in changed files
        private bool commandIncomplete = false; // Flag to check if the command has run completely.
        private bool hasError = false;

        // Spinner wheel animation things
        private List<Texture2D> gifFrames = new List<Texture2D>();
        private int currentFrame = 0;
        private float frameRate = 0.1f; // 0.1 sec per frame
        private double lastFrameTime;

        private const float textScreenTime = 5f;
        private string cacheProcessingLabel;

        private void OnEnable()
        {
            CLIWrapper.isWindowActive = true;
            UpdateTitle();

            GitEvents.RefreshTreeWindow +=
                OnEditorUpdate; //  Is triggered in QueueRefresh after Status command is executed
            GitEvents.OnCommandOutputReceived += OnCommandOutputReceived;

            // Is triggered in Plugin Initializer after HandleConnectMessage. To change the windows view form Connected/ConnectToGit/PauseGit/TryAgain
            GitEvents.RefreshView += RefreshView;
            IoUnityGitUpdater.Changed += OnUpdateStateChanged;
            EditorApplication.update -= PumpMainThreadQueue;
            EditorApplication.update += PumpMainThreadQueue;
        }

        private void OnDisable()
        {
            CLIWrapper.isWindowActive = false;
            GitEvents.RefreshTreeWindow -= OnEditorUpdate;
            GitEvents.OnCommandOutputReceived -= OnCommandOutputReceived;
            GitEvents.RefreshView -= RefreshView;
            IoUnityGitUpdater.Changed -= OnUpdateStateChanged;
            EditorApplication.update -= PumpMainThreadQueue;
            syncStateRefreshing = false;
            syncStateRefreshPending = false;
        }

        /// <summary>更新检查结果变化时，刷新页脚上的新版本提示。</summary>
        private void OnUpdateStateChanged()
        {
            Label updateLabel = rootVisualElement.Q<Label>("UpdateHint");
            if (updateLabel != null) ApplyUpdateHint(updateLabel);
        }

        /// <summary>按当前检查结果设置「有新版本」提示的文字、颜色和是否显示。</summary>
        /// <param name="updateLabel">页脚里的更新提示标签</param>
        private static void ApplyUpdateHint(Label updateLabel)
        {
            if (IoUnityGitUpdater.IsUpdating)
            {
                updateLabel.text = "正在更新…";
                updateLabel.style.display = DisplayStyle.Flex;
                return;
            }

            if (!IoUnityGitUpdater.HasUpdate)
            {
                updateLabel.style.display = DisplayStyle.None;
                return;
            }

            updateLabel.text = IoUnityGitUpdater.CanAutoUpdate
                ? $"有新版本 {IoUnityGitUpdater.LatestVersion}，点击更新"
                : $"有新版本 {IoUnityGitUpdater.LatestVersion}";
            updateLabel.tooltip = IoUnityGitUpdater.CanAutoUpdate
                ? "点击更新到最新版本"
                : "当前是本地安装，请手动更新插件";
            updateLabel.style.display = DisplayStyle.Flex;
        }

        private void OnEditorUpdate()
        {
            ChangingIndRefreshButton(true);

            if (!CLIWrapper.isWindowActive) return;

            // 状态刷新只更新现有界面，不再销毁整棵 UI 再重建
            if (root == null)
            {
                CreateGUI();
                return;
            }

            RefreshView();
        }

        [MenuItem("Window/ioUnityGit")]
        public static void ShowWindow()
        {
            GetWindow<IoUnityGitWindow>();
        }

        // 窗口标题与图标（使用 Unity 内置的版本控制图标，窗口从布局恢复时也会走这里）
        private void UpdateTitle()
        {
            titleContent = new GUIContent("ioUnityGit", EditorGUIUtility.IconContent("d_UnityEditor.VersionControl").image);
        }

        public void CreateGUI()
        {
            root = rootVisualElement;
            // Unity 可能在状态刷新之后再次调用 CreateGUI，先清空避免界面叠两层
            root.Clear();

            VisualElement labelFromUXML = m_VisualTreeAsset.Instantiate();
            // TemplateContainer 默认不会撑满窗口高度，需要显式 flex-grow，
            // 否则提交区域无法固定在窗口最下方
            labelFromUXML.style.flexGrow = 1;
            root.Add(labelFromUXML);
            root.Add(CreateFooter());

            //  Getting windows in the flow
            connectGitView = root.Q<VisualElement>("ConnectGit");
            checkingProjectStatusView = root.Q<VisualElement>("CheckingProjectStatus");
            connectTryAgainView = root.Q<VisualElement>("ConnectTryAgain");
            connectedView = root.Q<VisualElement>("Connected");
            reconnectView = root.Q<VisualElement>("PauseGit");
            playModeView = root.Q<VisualElement>("PlayModeGit");

            connectedUiBound = false;
            treeViewBound = false;
            lastTreeSignature = null;

            RefreshView();
        }

        /// <summary>创建窗口右下角的页脚：新版本提示、版本号与版权信息。</summary>
        /// <returns>页脚元素</returns>
        private static VisualElement CreateFooter()
        {
            var row = new VisualElement { name = "FooterRow" };
            row.style.flexGrow = 0;
            row.style.flexShrink = 0;
            row.style.flexDirection = FlexDirection.Row;
            row.style.justifyContent = Justify.FlexEnd;
            row.style.alignItems = Align.Center;
            row.style.marginRight = 10;
            row.style.marginBottom = 4;

            var updateHint = new Label
            {
                name = "UpdateHint"
            };
            updateHint.style.fontSize = 10;
            updateHint.style.color = new Color(0.45f, 0.75f, 1f, 1f);
            updateHint.style.marginRight = 8;
            updateHint.style.unityFontStyleAndWeight = FontStyle.Bold;
            updateHint.RegisterCallback<ClickEvent>(_ => IoUnityGitUpdater.UpdateToLatest());
            ApplyUpdateHint(updateHint);
            row.Add(updateHint);

            var footer = new Label(IoUnityGitInfo.FooterText)
            {
                name = "Footer",
                tooltip = IoUnityGitInfo.FooterTooltip
            };
            footer.style.fontSize = 10;
            footer.style.color = new Color(0.55f, 0.55f, 0.55f, 1f);
            footer.style.unityTextAlign = TextAnchor.MiddleRight;
            footer.RegisterCallback<ClickEvent>(_ => IoUnityGitInfo.OpenHome());
            row.Add(footer);
            return row;
        }

        private void RefreshView()
        {
            // Don't refresh view if UI elements are not initialized yet
            if (root == null)
            {
                GitLogger.LogWarning("RefreshView called before UI initialization");
                return;
            }

            if (PluginInitializer.IsPlaymode)
            {
                ShowPlayModeWindow();
            }
            else if (PluginInitializer.IsCheckingProjectStatus)
            {
                ShowCheckingProjectStatus();
            }
            else if (PluginInitializer.IsNotGitRepository)
            {
                ShowNoProjectError();
            }
            else if (PluginInitializer.IsInitialized && PluginInitializer.IsConnected)
            {
                ShowConnectedWindow();
                CheckConflictedFiles();
                showCachedProcessingLabel();
            }
            else
            {
                ShowConnectWindow();
                showCachedProcessingLabel();
            }
        }

        private void showCachedProcessingLabel()
        {
            if (commandIncomplete && processingTextLabel != null)
            {
                processingTextLabel.text =
                    string.IsNullOrEmpty(cacheProcessingLabel) ? "Processing..." : cacheProcessingLabel;
                StartSpinnerAnimation();
            }
        }

        private void CreateTreeUnity(ListView treeView)
        {
            if (treeView == null)
            {
                GitLogger.LogError("TreeView is null!");
                return;
            }

            projectRoot = GetCliProjectStructure();

            if (projectRoot == null || projectRoot.Children.Count == 0)
            {
                GitLogger.LogWarning("No project structure data found or children are empty.");
                return;
            }
            else
            {
                GitLogger.Log(
                    $"Project Root found: {projectRoot.Name}, Child Count: {projectRoot.Children.Count}");
            }

            treeViewItems.Clear(); // Clear any previous data
            int idCounter = 0;
            PopulateTreeItems(projectRoot, treeViewItems, ref idCounter);

            // 将树先序展开为扁平列表，交给 ListView 显示（层级用缩进表示）
            flatTreeItems.Clear();
            foreach (var rootItem in treeViewItems)
            {
                FlattenTreeItems(rootItem, flatTreeItems);
            }

            treeView.itemsSource = flatTreeItems;
            treeView.fixedItemHeight = 22;

            if (treeViewBound)
            {
                treeView.Rebuild();
                return;
            }

            treeViewBound = true;
            treeView.makeItem = () =>
            {
                var container = new VisualElement { style = { flexDirection = FlexDirection.Row } };

                // 折叠/展开箭头：2021.3 的 UIElements.TreeView 不可用，这里自己实现文件夹折叠
                var foldout = new Label { name = "foldout" };
                foldout.style.width = 16;
                foldout.style.marginTop = 3;
                foldout.style.unityTextAlign = TextAnchor.MiddleCenter;
                foldout.style.fontSize = 9;
                foldout.RegisterCallback<ClickEvent>(evt =>
                {
                    if (foldout.userData is ProjectData folder)
                    {
                        ToggleFolder(folder);
                    }

                    evt.StopPropagation();
                });
                container.Add(foldout);

                var checkbox = new Toggle { name = "checkbox" };
                checkbox.style.marginRight = 5;
                checkbox.style.marginTop = 3.5f;

                checkbox.RegisterCallback<ChangeEvent<bool>>(evt =>
                {
                    if (inProcess || hasConflict)
                    {
                        // Revert the toggle to the old state
                        checkbox.SetValueWithoutNotify(!evt.newValue);
                        return;
                    }

                    if (!PluginInitializer.IsConnected)
                    {
                        RefreshView();
                        return;
                    }

                    var itemData = (ProjectData)checkbox.userData;
                    bool isChecked = evt.newValue;

                    var selectedItems = treeView.selectedIndices
                        .Select(i => flatTreeItems[i]).ToList();

                    if (selectedItems.Count > 1)
                    {
                        // Apply the checked state to all selected files
                        foreach (var selectedItem in selectedItems)
                        {
                            selectedItem.IsChecked = isChecked;
                        }
                    }
                    else
                    {
                        // If only one file is selected, toggle it normally
                        itemData.IsChecked = isChecked;
                    }

                    // If the item is a directory, update all its children
                    if (itemData.IsDirectory && itemData.Children != null && itemData.Children.Any())
                    {
                        SetAllCheckboxesRecursive(itemData.Children, isChecked);
                    }

                    var isAnyFileSelected = IsAnyFileSelected();
                    var isCommitMessageFieldFilled = IsCommitMessageFieldFilled();
                    commitButton.SetEnabled(isAnyFileSelected && isCommitMessageFieldFilled); // Update the commit button state
                    revertButton.SetEnabled(isAnyFileSelected); // Update the revert button state
                    SetCommitFieldsEnabled(HasFilesListed());
                    // Refresh all visible items in the tree view
                    treeView.RefreshItems();
                });

                var icon = new Image { name = "icon" };
                icon.style.width = 16;
                icon.style.height = 16;
                icon.style.marginTop = 3;

                var label = new Label { name = "name" };
                label.style.marginTop = 3;

                container.Add(checkbox);
                container.Add(icon);
                container.Add(label);

                // Register context click handler
                container.RegisterCallback<ContextClickEvent>(OnTreeItemContextClick);

                return container;
            };

            treeView.bindItem = (element, index) =>
            {
                var itemData = flatTreeItems[index];

                // Store itemData in container's userData for context menu access
                element.userData = itemData;

                // 按层级深度缩进，模拟树形结构
                int depth = 0;
                for (var p = itemData.Parent; p != null; p = p.Parent) depth++;
                element.style.paddingLeft = depth * 15;

                // 只有带子节点的文件夹才显示折叠箭头，其余用空白占位以保持对齐
                var foldout = element.Q<Label>("foldout");
                bool hasChildren = itemData.IsDirectory && itemData.Children != null && itemData.Children.Count > 0;
                foldout.userData = hasChildren ? itemData : null;
                foldout.text = !hasChildren ? "" : (IsCollapsed(itemData) ? "▶" : "▼");

                var checkbox = element.Q<Toggle>("checkbox");
                checkbox.userData = itemData;

                checkbox.SetValueWithoutNotify(itemData.IsChecked);

                var icon = element.Q<Image>("icon");
                var nameLabel = element.Q<Label>("name");

                nameLabel.text = itemData.Name;

                // Set the appropriate color based on the status using StyleColor
                switch (itemData.Status)
                {
                    case "A": // Added files
                        nameLabel.style.color = new StyleColor(EditorColors.GREEN);
                        break;
                    case "M": // Modified files
                        nameLabel.style.color = new StyleColor(EditorColors.YELLOW);
                        break;
                    case "D": // Deleted files
                        nameLabel.style.color = new StyleColor(EditorColors.RED);
                        break;
                    default:
                        nameLabel.style.color = new StyleColor(Color.white);
                        break;
                }

                if (itemData.Icon != null)
                {
                    icon.image = itemData.Icon;
                }
                else
                {
                    // Fallback icon if necessary
                    icon.image = EditorGUIUtility.IconContent("Folder Icon").image as Texture2D;
                }

                // Show checkboxes for files, empty folders, and deleted folders
                if (itemData.IsDirectory)
                {
                    if (itemData.IsEmptyDirectory || itemData.Status == "D" || itemData.Status == "A")
                    {
                        checkbox.style.display = DisplayStyle.Flex;
                    }
                    else
                    {
                        checkbox.style.display = DisplayStyle.None;
                    }
                }
                else
                {
                    checkbox.style.display = DisplayStyle.Flex;
                }
            };

            treeView.selectionType = SelectionType.Multiple;
            treeView.Rebuild(); // Rebuild the list after setting items
        }

        /// <summary>文件夹当前是否处于折叠状态。</summary>
        /// <param name="node">树节点</param>
        private bool IsCollapsed(ProjectData node)
        {
            return node.Path != null && collapsedPaths.Contains(node.Path);
        }

        /// <summary>切换文件夹的折叠状态，并重新生成列表。</summary>
        /// <param name="folder">被点击的文件夹节点</param>
        private void ToggleFolder(ProjectData folder)
        {
            if (folder.Path == null) return;

            if (!collapsedPaths.Remove(folder.Path))
            {
                collapsedPaths.Add(folder.Path);
            }

            flatTreeItems.Clear();
            foreach (var rootItem in treeViewItems)
            {
                FlattenTreeItems(rootItem, flatTreeItems);
            }

            // 行数变化后原有的选中下标会指向别的行，先清掉
            treeView.ClearSelection();
            treeView.Rebuild();
        }

        /// <summary>先序遍历，把树节点展开到扁平列表中（已折叠文件夹的子节点不加入）。</summary>
        /// <param name="node">当前节点</param>
        /// <param name="result">输出的扁平列表</param>
        private void FlattenTreeItems(ProjectData node, List<ProjectData> result)
        {
            result.Add(node);
            if (node.Children == null || IsCollapsed(node)) return;
            foreach (var child in node.Children)
            {
                FlattenTreeItems(child, result);
            }
        }

        /// <summary>给树节点分配 Id，供列表显示使用。</summary>
        /// <param name="data">当前节点</param>
        /// <param name="items">收集根节点的列表</param>
        /// <param name="idCounter">下一个可用 Id</param>
        private void PopulateTreeItems(ProjectData data, List<ProjectData> items, ref int idCounter)
        {
            foreach (var child in data.Children)
            {
                child.Parent = data; // Set the parent reference for the child
                PopulateTreeItems(child, items, ref idCounter);
            }

            data.Id = idCounter++; // Assign the id to the data
            if (data.Parent == null)
            {
                items.Add(data);
            }
        }

        /// <summary>按资源路径取列表图标，结果会缓存，避免每次重建树都重新加载资源。</summary>
        /// <param name="relativePath">相对 Unity 项目的资源路径</param>
        /// <returns>图标贴图；找不到时返回 null</returns>
        private Texture2D GetFileIcon(string relativePath)
        {
            relativePath = relativePath.Replace('\\', '/');

            // Packages 下的资源不能再拼到 Assets 前面
            if (!relativePath.StartsWith(assetsFolderName + "/", StringComparison.OrdinalIgnoreCase)
                && !relativePath.Equals(assetsFolderName, StringComparison.OrdinalIgnoreCase)
                && !relativePath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                && !relativePath.Equals("Packages", StringComparison.OrdinalIgnoreCase))
            {
                relativePath = assetsFolderName + "/" + relativePath.TrimStart('/');
            }

            if (fileIconCache.TryGetValue(relativePath, out var cachedIcon) && cachedIcon != null)
            {
                return cachedIcon;
            }

            Texture cached = AssetDatabase.GetCachedIcon(relativePath);
            Texture2D icon = cached as Texture2D;
            if (icon == null)
            {
                string extension = Path.GetExtension(relativePath).ToLowerInvariant();
                string iconName = GetIconNameForExtension(extension);
                GUIContent iconContent = EditorGUIUtility.IconContent(iconName);
                icon = iconContent?.image as Texture2D;
            }

            if (icon != null)
            {
                fileIconCache[relativePath] = icon;
            }

            return icon;
        }

        private string GetIconNameForExtension(string extension)
        {
            switch (extension)
            {
                case ".cs":
                    return "cs Script Icon";
                case ".js":
                    return "Js Script Icon";
                case ".boo":
                    return "Boo Script Icon";
                case ".shader":
                    return "Shader Icon";
                case ".png":
                case ".jpg":
                case ".jpeg":
                case ".tga":
                case ".psd":
                case ".gif":
                    return "Texture Icon";
                case ".mat":
                    return "Material Icon";
                case ".prefab":
                    return "Prefab Icon";
                case ".fbx":
                case ".obj":
                    return "Mesh Icon";
                case ".anim":
                    return "Animation Icon";
                case ".controller":
                    return "AnimatorController Icon";
                case ".ttf":
                case ".otf":
                case ".fon":
                    return "Font Icon";
                case ".txt":
                case ".xml":
                case ".json":
                    return "TextAsset Icon";
                case ".unity":
                    return "SceneAsset Icon";
                case ".asset":
                    return "ScriptableObject Icon";
                case ".wav":
                case ".mp3":
                case ".ogg":
                    return "AudioClip Icon";
                // Add more cases as needed for different file types
                default:
                    return "DefaultAsset Icon";
            }
        }

        private ProjectData GetCliProjectStructure()
        {
            CLIStatus status = DataManager.GetStatus();
            if (status == null)
            {
                GitLogger.LogWarning("CLIStatus is null");
                CLIWrapper.Status();
                return new ProjectData { Name = "No CLI Data" };
            }

            projectPath = Directory.GetParent(Application.dataPath)?.FullName;

            string projectName = Directory.GetParent(Application.dataPath)?.Name;
            string rootRelativePath = projectPath.Substring(CLIConstants.WorkingDirectory.Length)
                .TrimStart(Path.DirectorySeparatorChar);

            var projectRoot = new ProjectData
            {
                Name = projectName,
                Path = projectPath,
                IsDirectory = true,
                IsEmptyDirectory = false,
                Status = "Unknown",
                CommitPath = rootRelativePath
            };

            // 每个文件夹用字典查找子目录，避免文件一多就变成逐个扫描
            var folderIndex = new Dictionary<ProjectData, Dictionary<string, ProjectData>>();

            // Function to find or create a node in the project data tree based on the given path
            Func<string, ProjectData, ProjectData> findOrCreatePath = null;
            findOrCreatePath = (path, currentNode) =>
            {
                if (string.IsNullOrEmpty(path))
                    return currentNode;

                string[] parts = path.Split(new char[] { '/', '\\' }, 2);
                string currentPart = parts[0];
                string remainingPath = parts.Length > 1 ? parts[1] : "";

                if (!folderIndex.TryGetValue(currentNode, out var childrenByName))
                {
                    childrenByName = new Dictionary<string, ProjectData>(StringComparer.OrdinalIgnoreCase);
                    folderIndex[currentNode] = childrenByName;
                    foreach (var child in currentNode.Children)
                    {
                        if (child.IsDirectory) childrenByName[child.Name] = child;
                    }
                }

                if (!childrenByName.TryGetValue(currentPart, out var childNode))
                {
                    string fullPath = currentNode.Path != null
                        ? Path.Combine(currentNode.Path, currentPart)
                        : currentPart;

                    // Calculate the CommitPath
                    string commitPath = !string.IsNullOrEmpty(currentNode.CommitPath)
                        ? Path.Combine(currentNode.CommitPath, currentPart)
                        : currentPart;

                    childNode = new ProjectData(currentPart, fullPath, true)
                    {
                        Parent = currentNode,
                        CommitPath = commitPath // Set the CommitPath for the directory
                    };
                    currentNode.Children.Add(childNode);
                    childrenByName[currentPart] = childNode;
                }

                return findOrCreatePath(remainingPath, childNode);
            };

            Action<Dictionary<string, string>, ProjectData> addFilesToStructure = (files, rootNode) =>
            {
                HashSet<string> processedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 收集所有改动文件的祖先目录，用于判断「已删除且名称带点」的文件夹
                HashSet<string> dirPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in files.Keys)
                {
                    string p = key.Replace('\\', '/');
                    int idx = p.LastIndexOf('/');
                    while (idx > 0)
                    {
                        p = p.Substring(0, idx);
                        if (!dirPrefixes.Add(p)) break; // 已收集过该目录及其祖先
                        idx = p.LastIndexOf('/');
                    }
                }

                foreach (var file in files)
                {
                    string relativePath = file.Key; // e.g., "Assets/New Folder 1/New Folder/New Folder/One.cs"
                    string statusFlag = file.Value; // e.g., "D"
                    string fullPath = Path.Combine(CLIConstants.WorkingDirectory, relativePath);

                    if (!fullPath.StartsWith(projectPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string projectRelativePath = fullPath.Replace(projectPath, "")
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                    if (relativePath.EndsWith(".meta"))
                    {
                        string baseRelativePath = relativePath.Substring(0, relativePath.Length - 5); // Remove ".meta"
                        string baseFullPath = fullPath.Substring(0, fullPath.Length - 5);
                        string baseProjectRelativePath = baseFullPath.Replace(projectPath, "")
                            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                        // 判断 .meta 对应的是文件夹还是文件（文件夹名可能带点，如 xxx.fbm、xxx.bundle）
                        bool isDirectory = IsDirectoryMeta(baseFullPath, baseRelativePath, dirPrefixes);

                        if (isDirectory)
                        {
                            // It's an empty or deleted folder
                            ProjectData directoryNode = findOrCreatePath(Path.GetDirectoryName(baseProjectRelativePath),
                                rootNode);

                            // Avoid adding duplicate folders
                            if (!directoryNode.Children.Exists(c =>
                                    c.Name.Equals(Path.GetFileName(baseFullPath), StringComparison.OrdinalIgnoreCase) &&
                                    c.IsDirectory))
                            {
                                string folderName = Path.GetFileName(baseFullPath);
                                string folderProjectRelativePath = baseProjectRelativePath;
                                string folderCommitPath = relativePath;

                                ProjectData newItem = new ProjectData
                                {
                                    Name = folderName,
                                    Path = folderProjectRelativePath,
                                    CommitPath = folderCommitPath, // Include ".meta" in CommitPath
                                    IsDirectory = true,
                                    IsEmptyDirectory = true,
                                    Status = statusFlag,
                                    Icon = GetFileIcon(folderProjectRelativePath)
                                };

                                directoryNode.Children.Add(newItem);
                                if (folderIndex.TryGetValue(directoryNode, out var siblingFolders))
                                {
                                    siblingFolders[folderName] = newItem;
                                }

                                processedPaths.Add(baseFullPath);
                            }
                        }
                        else
                        {
                            // It's a .meta file for a file (not a directory), skip processing
                            continue;
                        }
                    }
                    else
                    {
                        // Regular file
                        if (processedPaths.Contains(fullPath))
                            continue; // Skip if already processed

                        ProjectData directoryNode =
                            findOrCreatePath(Path.GetDirectoryName(projectRelativePath), rootNode);

                        ProjectData newItem = new ProjectData
                        {
                            Name = Path.GetFileName(fullPath),
                            Path = projectRelativePath,
                            CommitPath = relativePath,
                            IsDirectory = false,
                            Status = statusFlag,
                            Icon = GetFileIcon(projectRelativePath) // Use relative path
                        };

                        directoryNode.Children.Add(newItem);
                        processedPaths.Add(fullPath);
                    }
                }
            };

            Dictionary<string, string> combined = CombineStagedAndUnstaged(status.Staged, status.NotStaged);
            addFilesToStructure(combined, projectRoot);

            return projectRoot;
        }

        private Dictionary<string, string> CombineStagedAndUnstaged(Dictionary<string, string> stagedFiles,
            Dictionary<string, string> notStagedFiles)
        {
            Dictionary<string, string> combined = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Merge staged files
            if (stagedFiles != null)
            {
                foreach (var kvp in stagedFiles)
                {
                    combined[kvp.Key] = kvp.Value;
                }
            }

            // Merge not staged files
            if (notStagedFiles != null)
            {
                foreach (var kvp in notStagedFiles)
                {
                    if (!combined.ContainsKey(kvp.Key))
                    {
                        // Not in combined yet; just add it
                        combined[kvp.Key] = kvp.Value;
                    }
                    else
                    {
                        // It's in both dictionaries. Resolve the final status
                        string existingStatus = combined[kvp.Key];
                        string newStatus = kvp.Value;
                        combined[kvp.Key] = ResolveUnionStatus(existingStatus, newStatus);
                    }
                }
            }

            return combined;
        }

        /// <summary>
        /// Merges two status strings for the same file and returns a unified status.
        ///  resolving conflicts via ResolveUnionStatus when a file appears in both.
        ///  - "A" + "M" => "M"
        ///  - "M" + "M" => "M"
        ///  - "A" + "A" => "A"
        ///  - "D" (deleted) has highest priority
        ///  - "M" (modified) is next
        ///  - "A" (added) is lowest
        /// </summary>
        private string ResolveUnionStatus(string existingStatus, string newStatus)
        {
            // Put the statuses in a small set for easy checks
            var statuses = new HashSet<string> { existingStatus, newStatus };

            // If either state is "D" (Deleted), that usually takes precedence
            if (statuses.Contains("D"))
                return "D";

            // If either state is "M" (Modified), we unify as "M"
            if (statuses.Contains("M"))
                return "M";

            // If either state is "A" (Added), unify as "A"
            if (statuses.Contains("A"))
                return "A";

            // Otherwise, fall back to the existing status 
            // (or newStatus, or even "Unknown" if you prefer)
            return existingStatus;
        }

        private void SetAllCheckboxes(bool isChecked)
        {
            if (treeViewItems != null && treeViewItems.Count > 0)
            {
                SetAllCheckboxesRecursive(treeViewItems, isChecked);
                var isAnyFileSelected = IsAnyFileSelected();
                var isCommitMessageFieldFilled = IsCommitMessageFieldFilled();
                commitButton.SetEnabled(isAnyFileSelected && isCommitMessageFieldFilled);
                revertButton.SetEnabled(isAnyFileSelected);
                SetCommitFieldsEnabled(HasFilesListed());
            }

            // 只刷新可见行即可，Rebuild 会销毁并重建所有行
            treeView = rootVisualElement.Q<ListView>("TreeView");
            treeView.RefreshItems();
        }

        private void SetAllCheckboxesRecursive(IEnumerable<ProjectData> dataItems, bool isChecked)
        {
            foreach (var item in dataItems)
            {
                item.IsChecked = isChecked;
                if (item.Children != null && item.Children.Any())
                {
                    SetAllCheckboxesRecursive(item.Children, isChecked);
                }
            }
        }

        // Function to gather selected files, meta files, and handle deleted folders
        private List<string> GetSelectedFiles()
        {
            List<string> selectedFiles = new List<string>();

            CLIStatus status = DataManager.GetStatus();
            if (status == null) return selectedFiles;

            // 合并后的状态只计算一次（之前每个节点都重新合并一遍，文件一多就是 O(n²)）；
            // 去重用 HashSet，避免 List.Contains 的线性查找
            Dictionary<string, string> mergedFiles = CombineStagedAndUnstaged(status.Staged, status.NotStaged);
            var seen = new HashSet<string>();

            // Recursively add files and meta files, even if they are deleted
            AddSelectedFilesRecursive(projectRoot, selectedFiles, mergedFiles, seen);

            // Handle deleted folders and their meta files
            HandleDeletedFolders(projectRoot, selectedFiles, status.NotStaged, seen);

            return selectedFiles;
        }

        private bool IsAnyFileSelected()
        {
            if (inProcess)
            {
                return false;
            }
            else
            {
                // 输入摘要的每次按键、勾选的每次变化都会调用这里，必须足够快：
                // 只判断「有没有」，找到第一个选中的改动文件就立即返回
                CLIStatus status = DataManager.GetStatus();
                if (status == null || projectRoot == null) return false;

                Dictionary<string, string> mergedFiles = CombineStagedAndUnstaged(status.Staged, status.NotStaged);
                return AnyNodeSelected(projectRoot, mergedFiles);
            }
        }

        /// <summary>递归判断是否存在「已勾选且确实有改动」的节点，找到即返回。</summary>
        /// <param name="node">起始节点</param>
        /// <param name="mergedFiles">合并后的改动文件表</param>
        private static bool AnyNodeSelected(ProjectData node, Dictionary<string, string> mergedFiles)
        {
            if (node.IsChecked && node.CommitPath != null && mergedFiles.ContainsKey(node.CommitPath)) return true;
            if (node.Children == null) return false;

            foreach (var child in node.Children)
            {
                if (AnyNodeSelected(child, mergedFiles)) return true;
            }

            return false;
        }

        private bool IsCommitMessageFieldFilled()
        {
            // 只有摘要是必填的，描述可以为空
            return commitSummaryField != null && !string.IsNullOrWhiteSpace(commitSummaryField.value);
        }

        /// <summary>组合最终的提交信息：摘要 + 空行 + 描述（描述为空时只有摘要）。</summary>
        /// <returns>完整提交信息</returns>
        private string BuildCommitMessage()
        {
            string summary = commitSummaryField.value.Trim();
            string description = commitDescriptionField.value.Trim();
            return string.IsNullOrEmpty(description) ? summary : summary + "\n\n" + description;
        }

        /// <summary>同时启用/禁用摘要与描述输入框。</summary>
        /// <param name="enabled">是否可编辑</param>
        private void SetCommitFieldsEnabled(bool enabled)
        {
            commitSummaryField?.SetEnabled(enabled);
            commitDescriptionField?.SetEnabled(enabled);
        }

        /// <summary>提交成功后清空摘要和描述，避免下次误用上一次的提交信息。</summary>
        private void ClearCommitMessageFields()
        {
            if (commitSummaryField != null) commitSummaryField.value = string.Empty;
            if (commitDescriptionField != null) commitDescriptionField.value = string.Empty;
        }

        /// <summary>
        /// 给输入框加上灰色占位提示（2021.3 的 TextField 没有 placeholder 功能，这里手动实现）。
        /// </summary>
        /// <param name="field">目标输入框</param>
        /// <param name="placeholder">占位文字</param>
        private static void AttachPlaceholder(TextField field, string placeholder)
        {
            VisualElement input = field.Q(className: TextField.inputUssClassName);
            if (input == null) return;

            var hint = new Label(placeholder)
            {
                pickingMode = PickingMode.Ignore,
                style =
                {
                    position = Position.Absolute,
                    left = 4,
                    top = 2,
                    color = new StyleColor(new Color(1f, 1f, 1f, 0.35f))
                }
            };
            input.Add(hint);

            hint.style.display = string.IsNullOrEmpty(field.value) ? DisplayStyle.Flex : DisplayStyle.None;
            field.RegisterValueChangedCallback(evt =>
                hint.style.display = string.IsNullOrEmpty(evt.newValue) ? DisplayStyle.Flex : DisplayStyle.None);
        }

        private bool HasFilesListed()
        {
            return treeViewItems != null && treeViewItems.Count > 0;
        }

        private bool AddSelectedFilesRecursive(ProjectData node, List<string> selectedFiles,
            Dictionary<string, string> mergedFiles, HashSet<string> seen)
        {
            bool hasFileSelected = false;

            if (node.IsChecked)
            {
                if (node.IsDirectory)
                {
                    // For empty or deleted directories, the CommitPath includes ".meta"
                    if (mergedFiles.ContainsKey(node.CommitPath) && seen.Add(node.CommitPath))
                    {
                        selectedFiles.Add(node.CommitPath);
                    }

                    hasFileSelected = true;

                    // If the directory is deleted, include all child items
                    if (node.Status == "D" && node.Children != null)
                    {
                        foreach (var child in node.Children)
                        {
                            child.IsChecked = true; // Mark child as checked
                            AddSelectedFilesRecursive(child, selectedFiles, mergedFiles, seen);
                        }
                    }
                }
                else
                {
                    // Node is a file
                    if (mergedFiles.ContainsKey(node.CommitPath) && seen.Add(node.CommitPath))
                    {
                        selectedFiles.Add(node.CommitPath);

                        // Check for .meta file if you want
                        string metaFilePath = node.CommitPath + ".meta";
                        if (mergedFiles.ContainsKey(metaFilePath) && seen.Add(metaFilePath))
                        {
                            selectedFiles.Add(metaFilePath);
                        }

                        hasFileSelected = true;
                    }
                }
            }

            // Process children
            if (node.Children != null)
            {
                foreach (var child in node.Children)
                {
                    bool childHasFileSelected = AddSelectedFilesRecursive(child, selectedFiles, mergedFiles, seen);
                    if (childHasFileSelected)
                    {
                        hasFileSelected = true;
                    }
                }
            }

            // If any file in this folder is selected, add the folder's .meta file
            if (hasFileSelected && node.IsDirectory && node.CommitPath != node.Parent?.CommitPath)
            {
                if (mergedFiles.ContainsKey(node.CommitPath) && seen.Add(node.CommitPath))
                {
                    selectedFiles.Add(node.CommitPath);
                }
                // Also process parent folders...
            }

            return hasFileSelected;
        }

        private void AddUncommittedParentFolders(ProjectData node, List<string> selectedFiles,
            Dictionary<string, string> notStagedFiles)
        {
            if (node == null || string.IsNullOrEmpty(node.CommitPath))
            {
                return; // Stop recursion if no parent
            }

            // For directories, CommitPath includes .meta
            if (notStagedFiles.ContainsKey(node.CommitPath) && !selectedFiles.Contains(node.CommitPath))
            {
                selectedFiles.Add(node.CommitPath); // Add the .meta file
            }

            // Recursively add parent folders and their .meta files
            if (node.Parent != null)
            {
                AddUncommittedParentFolders(node.Parent, selectedFiles, notStagedFiles);
            }
        }

        private void HandleDeletedFolders(ProjectData node, List<string> selectedFiles,
            Dictionary<string, string> notStagedFiles, HashSet<string> seen)
        {
            if (notStagedFiles == null) return;

            if (node.IsChecked && node.Status == "D") // Check if the node is checked and deleted
            {
                // Add the node's commit path if it's in notStagedFiles
                if (notStagedFiles.ContainsKey(node.CommitPath) && seen.Add(node.CommitPath))
                {
                    selectedFiles.Add(node.CommitPath);
                }

                // Add the corresponding .meta file
                string metaFilePath = node.CommitPath + ".meta";
                if (notStagedFiles.ContainsKey(metaFilePath) && seen.Add(metaFilePath))
                {
                    selectedFiles.Add(metaFilePath);
                }

                // Recursively process child nodes to include them
                if (node.Children != null)
                {
                    foreach (var child in node.Children)
                    {
                        // Mark the child as checked
                        child.IsChecked = true;

                        // Recursively call HandleDeletedFolders on the child
                        HandleDeletedFolders(child, selectedFiles, notStagedFiles, seen);
                    }
                }
            }
        }

        /// <summary>判断某个 .meta 文件对应的资源是否为文件夹。</summary>
        /// <param name="baseFullPath">去掉 .meta 后的绝对路径</param>
        /// <param name="baseRelativePath">去掉 .meta 后相对仓库根目录的路径</param>
        /// <param name="dirPrefixes">所有改动文件的祖先目录集合（用于资源已被删除时判断）；可为 null</param>
        /// <returns>true 表示对应文件夹</returns>
        private static bool IsDirectoryMeta(string baseFullPath, string baseRelativePath, HashSet<string> dirPrefixes)
        {
            // 以磁盘实际情况为准：不能只看扩展名，文件夹名可能带点（如 Niao.fbm、AVProVideo.bundle）
            if (Directory.Exists(baseFullPath)) return true;
            if (File.Exists(baseFullPath)) return false;

            // 资源已被删除，无法探测磁盘：看是否有其他改动位于该路径之下，否则退回扩展名判断
            if (dirPrefixes != null && dirPrefixes.Contains(baseRelativePath.Replace('\\', '/'))) return true;
            return !Path.HasExtension(baseFullPath);
        }

        private (int totalMetaFiles, int totalNonMetaFiles) CalculateTotalChanges()
        {
            processedFiles.Clear();
            hasMetaFile = false;

            CLIStatus status = DataManager.GetStatus();
            int totalMetaFiles = 0;
            int totalNonMetaFiles = 0;

            // Ensure projectPath is initialized
            if (string.IsNullOrEmpty(projectPath))
            {
                projectPath = Directory.GetParent(Application.dataPath).FullName;
            }

            if (status == null)
            {
                return (0, 0);
            }

            // Merge staged & not staged into a single dictionary
            Dictionary<string, string> merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Add staged files first
            if (status.Staged != null)
            {
                foreach (var kvp in status.Staged)
                {
                    merged[kvp.Key] = kvp.Value;
                }
            }

            // Merge not staged
            if (status.NotStaged != null)
            {
                foreach (var kvp in status.NotStaged)
                {
                    if (!merged.ContainsKey(kvp.Key))
                    {
                        // Not in merged yet, just add it
                        merged[kvp.Key] = kvp.Value;
                    }
                    else
                    {
                        // It's in both. Decide how to unify statuses:
                        string existingStatus = merged[kvp.Key];
                        string newStatus = kvp.Value;
                        merged[kvp.Key] = ResolveUnionStatus(existingStatus, newStatus);
                    }
                }
            }

            // 已删除且名称带点的文件夹，靠祖先目录集合判断，避免每个 meta 都去猜扩展名
            var dirPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in merged.Keys)
            {
                string p = key.Replace('\\', '/');
                int idx = p.LastIndexOf('/');
                while (idx > 0)
                {
                    p = p.Substring(0, idx);
                    if (!dirPrefixes.Add(p)) break;
                    idx = p.LastIndexOf('/');
                }
            }

            foreach (var entry in merged)
            {
                string filePath = entry.Key; // e.g., "Assets/SomeFile.cs"
                string statusFlag = entry.Value;
                string fullPath = Path.Combine(CLIConstants.WorkingDirectory, filePath);

                // Exclude files outside the Unity project
                if (!fullPath.StartsWith(projectPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Skip if already processed
                if (processedFiles.Contains(fullPath))
                    continue;

                if (filePath.EndsWith(".meta"))
                {
                    hasMetaFile = true; // The changed files contain meta file

                    // It's a .meta file
                    string baseFilePath = fullPath.Substring(0, fullPath.Length - 5); // remove ".meta"

                    // 文件夹的 .meta 不计入文件数
                    if (IsDirectoryMeta(baseFilePath, filePath.Substring(0, filePath.Length - 5), dirPrefixes))
                        continue;

                    // It's a file's .meta => count it if we haven't processed the base file
                    if (!processedFiles.Contains(baseFilePath))
                    {
                        processedFiles.Add(baseFilePath);
                        totalMetaFiles++;
                    }
                }
                else
                {
                    // It's a regular file
                    processedFiles.Add(fullPath);
                    totalNonMetaFiles++;
                }
            }

            return (totalMetaFiles, totalNonMetaFiles);
        }

        private void OnCommandOutputReceived(string output)
        {
            GitLogger.LogError(output);

            // 命令结果可能从后台线程发来，交回主线程更新界面
            mainThreadQueue.Enqueue(() =>
            {
                // Skip if UI elements are not initialized yet (window not in Connected view)
                if (processingTextLabel == null) return;

                //prevent certain CLI outputs from being shown in the processing label
                string[] ignoredOutputs = new string[] { "UserList", "Output:", "LockList" };
                if (ignoredOutputs.Any(ignored => output.Contains(ignored, StringComparison.OrdinalIgnoreCase)) ||
                    hasError)
                {
                    return;
                }

                // Handle errors explicitly
                if (output.Contains("\"error\":"))
                {
                    // 详细的 git 错误已由 CLIWrapper 写入控制台，这里只在界面上给出简短提示
                    processingTextLabel.text = "操作失败，详情请查看 Console 窗口。";


                    processingTextLabel.style.color = EditorColors.RED;
                    hasError = true;
                    commandIncomplete = false;
                    SettingStateToNormal();
                    StopSpinnerAnimation();
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedExecution(textScreenTime));
                    return;
                }

                // 后台 fetch 完成：只更新「远程有新提交」的提示，不动处理中的文字与转圈动画
                if (output.Contains("Fetch Command Completed", StringComparison.OrdinalIgnoreCase))
                {
                    RefreshSyncState();
                    return;
                }

                StartSpinnerAnimation();
                if (output.Contains("Pushing git changes", StringComparison.OrdinalIgnoreCase))
                {
                    cacheProcessingLabel = "正在后台推送…";
                    processingTextLabel.text = cacheProcessingLabel;
                    GitLogger.LogWarning("Pushing git changes");
                    CLIWrapper.isStatusQueuedAfterCommand = false;
                    GitEvents.inProgress = false;
                    CLIWrapper.Status();
                }
                else if (output.Contains("Talking to Server", StringComparison.OrdinalIgnoreCase))
                {
                    cacheProcessingLabel = "正在与服务器通信…";
                    processingTextLabel.text = cacheProcessingLabel;
                    StartSpinnerAnimation();
                    SettingStateToNormal();
                }

                else if (output.Contains("Status Command Completed", StringComparison.OrdinalIgnoreCase))
                {
                    if (commandIncomplete)
                    {
                        processingTextLabel.text = cacheProcessingLabel;
                    }
                    else
                    {
                        processingTextLabel.text = "";
                        StopSpinnerAnimation();
                    }

                    GitLogger.Log("Status Command Complete Called");

                    // 状态刷新后顺带更新「待推送」数量：设置里新增远程地址、外部工具提交后都会走到这里
                    RefreshSyncState();

                    // 文件树由 QueueRefresh → OnEditorUpdate 刷新，这里不再重复建树
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedExecution(textScreenTime));
                }

                else if (output.Contains("Revert Command Completed", StringComparison.OrdinalIgnoreCase))
                {
                    processingTextLabel.style.color = EditorColors.GREEN;
                    processingTextLabel.text = "还原完成";
                    commandIncomplete = false;
                    SettingStateToNormal();
                    StopSpinnerAnimation();
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedStatus(textScreenTime - 2f));
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedExecution(textScreenTime));
                }
                else if (output.Contains("Push Command Completed", StringComparison.OrdinalIgnoreCase))
                {
                    commandIncomplete = false;
                    processingTextLabel.style.color = EditorColors.GREEN;
                    processingTextLabel.text = "推送完成";
                    SettingStateToNormal();
                    StopSpinnerAnimation();
                    // 推送完成后文件列表通常不变，必须强制重算待推送数量，不能沿用旧缓存
                    GitBackend.InvalidateSyncCache();
                    RefreshSyncState();
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedExecution(textScreenTime));
                }
                else if (output.Contains("Pull Command Completed", StringComparison.OrdinalIgnoreCase))
                {
                    commandIncomplete = false;
                    processingTextLabel.style.color = EditorColors.GREEN;
                    processingTextLabel.text = "拉取完成";
                    SettingStateToNormal();
                    StopSpinnerAnimation();
                    RefreshSyncState();
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedExecution(textScreenTime));
                }
                else if (output.Contains("Sync Command Completed", StringComparison.OrdinalIgnoreCase))
                {
                    RefreshSyncState();
                    commandIncomplete = false;
                    processingTextLabel.style.color = EditorColors.GREEN;
                    processingTextLabel.text = "同步完成";
                    SettingStateToNormal();
                    StopSpinnerAnimation();
                    // 提交已经成功，摘要和描述都清掉；失败时保留原文，方便改完再提交
                    ClearCommitMessageFields();
                    EditorCoroutineUtility.StartCoroutineOwnerless(DelayedExecution(textScreenTime));
                }
                else
                {
                    string trimmedOutput = output.Split('.')[0]
                        .Replace("{\"progress-text\": \"", "")
                        .Replace("\"}", "")
                        .Trim();
                    processingTextLabel.text = trimmedOutput;
                }
            });
        }

        private void SettingStateToNormal()
        {
            inProcess = false;
            GitEvents.inProgress = false;
            ChangingUIInProgress(true);
            commitButton?.SetEnabled(false);
            revertButton?.SetEnabled(false);
        }

        private void Update()
        {
            if (this.docked || this.hasFocus)
            {
                CLIWrapper.isWindowActive = true;
            }
        }

        private void ShowConnectWindow()
        {
            GitLogger.Log("ShowConnectWindow Shown");

            // Check if UI elements are initialized
            if (root == null || connectGitView == null)
            {
                GitLogger.LogWarning("UI elements not initialized yet in ShowConnectWindow");
                return;
            }

            connectGitView.style.display = DisplayStyle.Flex;
            checkingProjectStatusView.style.display = DisplayStyle.None;
            connectTryAgainView.style.display = DisplayStyle.None;
            connectedView.style.display = DisplayStyle.None;
            reconnectView.style.display = DisplayStyle.None;
            playModeView.style.display = DisplayStyle.None;

            //  Getting the Connect to Git window
            descriptionConnectWin = root.Q<Label>("DescriptionConnectWindow");
            connectToGit = root.Q<Button>("ConnectToGit");
            helpConeectWindButton = root.Q<Button>("HelpConnectWindow");

            connectToGit.text = "连接仓库";
            descriptionConnectWin.text =
                "连接项目的 Git 仓库，即可在 Unity 内查看文件状态、提交并同步改动。";

            connectToGit.SetEnabled(true);

            connectToGit.clickable.clicked -= ConnectToGit;
            helpConeectWindButton.clickable.clicked -= Help;

            connectToGit.clickable.clicked += ConnectToGit;
            helpConeectWindButton.clickable.clicked += Help;
        }

        private void ShowCheckingProjectStatus()
        {
            GitLogger.Log("ShowCheckingProjectStatus Shown");

            // Check if UI elements are initialized
            if (root == null || checkingProjectStatusView == null)
            {
                GitLogger.LogWarning("UI elements not initialized yet in ShowCheckingProjectStatus");
                return;
            }

            connectGitView.style.display = DisplayStyle.None;
            checkingProjectStatusView.style.display = DisplayStyle.Flex;
            connectTryAgainView.style.display = DisplayStyle.None;
            connectedView.style.display = DisplayStyle.None;
            reconnectView.style.display = DisplayStyle.None;
            playModeView.style.display = DisplayStyle.None;
        }

        private void ShowNoProjectError()
        {
            GitLogger.Log("ShowNoProjectError Shown");

            // Check if UI elements are initialized
            if (root == null || connectTryAgainView == null)
            {
                GitLogger.LogWarning("UI elements not initialized yet in ShowNoProjectError");
                return;
            }

            connectGitView.style.display = DisplayStyle.None;
            checkingProjectStatusView.style.display = DisplayStyle.None;
            connectTryAgainView.style.display = DisplayStyle.Flex;
            connectedView.style.display = DisplayStyle.None;
            reconnectView.style.display = DisplayStyle.None;
            playModeView.style.display = DisplayStyle.None;

            descriptionTryAgainWin = root.Q<Label>("DescriptionTryAgainWindow");
            tryAgainButton = root.Q<Button>("TryAgain");
            openFolderButton = root.Q<Button>("OpenFolder");
            helpTryAgainWindowButton = root.Q<Button>("HelpTryAgainWindow");

            descriptionTryAgainWin.text = noProjectErrorDescription;

            tryAgainButton.clickable.clicked -= PluginInitializer.StartConnection;
            openFolderButton.clickable.clicked -= GitChecker.OpenRepositoryFolder;
            helpTryAgainWindowButton.clickable.clicked -= Help;

            tryAgainButton.clickable.clicked += PluginInitializer.TryAgainConnection;
            openFolderButton.clickable.clicked += GitChecker.OpenRepositoryFolder;

            // 初始化仓库：打开设置窗口完成 git init、远程地址与认证配置
            var initRepoButton = root.Q<Button>("InitRepo");
            initRepoButton.clickable.clicked -= IoUnityGitSettingsWindow.ShowWindow;
            initRepoButton.clickable.clicked += IoUnityGitSettingsWindow.ShowWindow;
            helpTryAgainWindowButton.clickable.clicked += Help;
        }

        private void ShowConnectedWindow()
        {
            // Check if UI elements are initialized
            if (root == null || connectedView == null)
            {
                GitLogger.LogWarning("UI elements not initialized yet in ShowConnectedWindow");
                return;
            }

            connectGitView.style.display = DisplayStyle.None;
            checkingProjectStatusView.style.display = DisplayStyle.None;
            connectTryAgainView.style.display = DisplayStyle.None;
            connectedView.style.display = DisplayStyle.Flex;
            reconnectView.style.display = DisplayStyle.None;
            playModeView.style.display = DisplayStyle.None;

            // 提交摘要 / 描述输入框（样式见 uxml，占位提示由代码添加）
            commitSummaryField = root.Q<TextField>("CommitSummaryField");
            commitDescriptionField = root.Q<TextField>("CommitDescriptionField");
            connectedOpenFolderButton = root.Q<Button>("ConnectedOpenFolder");
            commitButton = root.Q<Button>("CommitButton");
            revertButton = root.Q<Button>("Revert");
            pushButton = root.Q<Button>("PushButton");
            syncHintLabel = root.Q<Label>("SyncHint");
            pullButton = root.Q<Button>("PullButton");
            spinnerImg = root.Q<Button>("Spinner");
            processingTextLabel = root.Q<Label>("ProcessingTextLabel");
            refreshButton = root.Q<Button>("Refresh");
            refreshButtonIcon = root.Q<VisualElement>("RefreshImg");
            loadingImg = root.Q<VisualElement>("LoadingImg");
            refreshImg = root.Q<VisualElement>("RefreshImg");
            disconnectButton = root.Q<Button>("Disconnect");
            helpConnectedWinButton = root.Q<Button>("ConnectedHelp");
            changesLabel = root.Q<Label>("ChangeCountLabel");
            allButton = root.Q<Button>("AllButton");
            noneButton = root.Q<Button>("NoneButton");
            emptyTreeDescriptionLabel = root.Q<Label>("EmptyTreeDescription");
            treeView = root.Q<ListView>("TreeView");
            onlyMetafilesDescriptionLabel = root.Q<Label>("OnlyMetafilesDescription");
            noticeLable = root.Q<Label>("Notice");
            conflictLable = root.Q<Label>("ConflictNotice");
            editWarningLabel = root.Q<Label>("EditWarningLabel");

            if (!connectedUiBound)
            {
                connectedUiBound = true;
                AttachPlaceholder(commitSummaryField, "摘要（必填）");
                AttachPlaceholder(commitDescriptionField, "描述（可选）");
                connectedOpenFolderButton.clickable.clicked -= GitChecker.OpenRepositoryFolder;
                connectedOpenFolderButton.clickable.clicked += GitChecker.OpenRepositoryFolder;
                commitButton.SetEnabled(false);
                revertButton.SetEnabled(false);
                pushButton.clickable.clicked += OnPushClicked;
                pullButton.clickable.clicked += OnPullClicked;

                var settingsButton = root.Q<Button>("Settings");
                settingsButton.clickable.clicked -= IoUnityGitSettingsWindow.ShowWindow;
                settingsButton.clickable.clicked += IoUnityGitSettingsWindow.ShowWindow;

                commitSummaryField.RegisterValueChangedCallback(evt =>
                {
                    commitButton.SetEnabled(!string.IsNullOrWhiteSpace(evt.newValue) && IsAnyFileSelected());
                });

                commitButton.clickable.clicked += OnCommitClicked;
                revertButton.clickable.clicked += OnRevertClicked;
                allButton.clickable.clicked += OnSelectAllClicked;
                noneButton.clickable.clicked += OnSelectNoneClicked;

                refreshButton.clickable.clicked -= Refresh;
                disconnectButton.clickable.clicked -= Disconnect;
                helpConnectedWinButton.clickable.clicked -= Help;
                refreshButton.clickable.clicked += Refresh;
                disconnectButton.clickable.clicked += Disconnect;
                helpConnectedWinButton.clickable.clicked += Help;
            }

            connectedOpenFolderButton.style.display = DisplayStyle.None;
            // 先按上次结果显示，再重算待推送数量；状态刷新后也不能沿用旧数字
            ApplySyncState();
            RefreshSyncState();
            spinnerImg.style.display = DisplayStyle.None;
            processingTextLabel.text = commandIncomplete ? cacheProcessingLabel : "";
            refreshButtonIcon.style.unityBackgroundImageTintColor =
                PluginInitializer.IsProjectOpen
                    ? new Color(1, 1, 1)
                    : EditorColors.YELLOW;
            onlyMetafilesDescriptionLabel.style.display = DisplayStyle.None;

            CLIStatus currentStatus = DataManager.GetStatus();
            string treeSignature = currentStatus != null ? GitBackend.Signature(currentStatus) : null;
            bool rebuildTree = treeSignature != lastTreeSignature || lastChangesLabelText == null;

            if (rebuildTree)
            {
                (int totalMetaFiles, int totalNonMetaFiles) = CalculateTotalChanges();
                int totalChanges = totalMetaFiles + totalNonMetaFiles;

                if (totalChanges == 0)
                {
                    lastChangesLabelText = " 没有改动的文件";
                }
                else if (totalNonMetaFiles == 1 && hasMetaFile)
                {
                    lastChangesLabelText = "1 个改动文件（不含 meta 文件）";
                }
                else if (totalMetaFiles > 0 && totalNonMetaFiles == 0) // Condition where there are only metafiles
                {
                    lastChangesLabelText = totalMetaFiles + " 个 meta 文件有改动";
                }
                else if (hasMetaFile)
                {
                    lastChangesLabelText = $"{totalNonMetaFiles} 个改动文件（不含 meta 文件）";
                }
                else
                {
                    lastChangesLabelText = $"{totalChanges} 个改动文件";
                }

                lastOnlyMetaVisible = totalMetaFiles > 0 && totalNonMetaFiles == 0;
                lastEmptyTreeVisible = totalChanges == 0;
                lastTreeSignature = treeSignature;
            }

            changesLabel.text = lastChangesLabelText;
            onlyMetafilesDescriptionLabel.style.display =
                lastOnlyMetaVisible ? DisplayStyle.Flex : DisplayStyle.None;
            emptyTreeDescriptionLabel.style.display = lastEmptyTreeVisible ? DisplayStyle.Flex : DisplayStyle.None;
            treeView.style.display = lastEmptyTreeVisible ? DisplayStyle.None : DisplayStyle.Flex;

            noticeLable.style.display = PluginInitializer.IsProjectOpen ? DisplayStyle.None : DisplayStyle.Flex;
            conflictLable.style.display = DisplayStyle.None;
            // 用 display 切换而不是透明度：隐藏时不占高度，提示紧贴提交表单上方
            editWarningLabel.style.display = DisplayStyle.None;
            loadingImg.style.display = DisplayStyle.None;
            refreshImg.style.display = DisplayStyle.Flex;

            if (rebuildTree)
            {
                CreateTreeUnity(treeView);
            }

            bool anySelected = IsAnyFileSelected();
            commitButton.SetEnabled(anySelected && IsCommitMessageFieldFilled());
            revertButton.SetEnabled(anySelected);
            SetCommitFieldsEnabled(HasFilesListed());
        }

        /// <summary>提交当前勾选的文件并同步。</summary>
        private void OnCommitClicked()
        {
            if (!PluginInitializer.IsConnected)
            {
                RefreshView();
                return;
            }

            string commitMessage = BuildCommitMessage();
            List<string> filesToCommit = GetSelectedFiles();

            // 已经拿到完整列表，直接用数量判断，不必再遍历一遍
            if (!inProcess && filesToCommit.Count > 0)
            {
                inProcess = true;
                treeView.SetEnabled(false);
                commandIncomplete = true;
                GitEvents.inProgress = true;
                ChangingUIInProgress(false);
                processingTextLabel.text = "正在处理…";
                StartSpinnerAnimation();
                CLIWrapper.Sync(commitMessage, filesToCommit.ToArray());
            }
            else
            {
                GitLogger.LogWarning("No files selected for commit.");
            }
        }

        /// <summary>还原当前勾选的文件。</summary>
        private void OnRevertClicked()
        {
            if (!PluginInitializer.IsConnected)
            {
                RefreshView();
                return;
            }

            List<string> filesToRevert = GetSelectedFiles();

            if (IsAnyFileSelected())
            {
                inProcess = true;
                treeView.SetEnabled(false);
                commandIncomplete = true;
                GitEvents.inProgress = true;
                ChangingUIInProgress(false);
                processingTextLabel.text = "正在还原…";
                StartSpinnerAnimation();
                CLIWrapper.Revert(RefreshOpenedViews, filesToRevert.ToArray());
            }
            else
            {
                GitLogger.LogWarning("No files selected for revert.");
            }
        }

        /// <summary>勾选全部改动。</summary>
        private void OnSelectAllClicked()
        {
            SetAllCheckboxes(true);
        }

        /// <summary>取消勾选全部改动。</summary>
        private void OnSelectNoneClicked()
        {
            SetAllCheckboxes(false);
        }

        /// <summary>点击「推送」：把本地尚未推送的提交推送到远程。</summary>
        private void OnPushClicked()
        {
            if (!PluginInitializer.IsConnected)
            {
                RefreshView();
                return;
            }

            if (inProcess) return;

            inProcess = true;
            treeView.SetEnabled(false);
            commandIncomplete = true;
            GitEvents.inProgress = true;
            ChangingUIInProgress(false);
            processingTextLabel.text = "正在推送…";
            StartSpinnerAnimation();
            CLIWrapper.Push();
        }

        /// <summary>点击「拉取」：拉取远程的新提交并合并到本地。</summary>
        private void OnPullClicked()
        {
            if (!PluginInitializer.IsConnected)
            {
                RefreshView();
                return;
            }

            if (inProcess) return;

            inProcess = true;
            treeView.SetEnabled(false);
            commandIncomplete = true;
            GitEvents.inProgress = true;
            ChangingUIInProgress(false);
            processingTextLabel.text = "正在拉取…";
            StartSpinnerAnimation();
            CLIWrapper.Pull();
        }

        /// <summary>在后台统计待推送 / 待拉取的提交数，完成后回到主线程刷新按钮与提示。</summary>
        private void RefreshSyncState()
        {
            int cachedAhead;
            int cachedBehind;
            // 状态刷新已经算出数量时直接显示，不要被尚未结束的后台统计挡住
            if (GitBackend.TryGetCachedSyncCounts(out cachedAhead, out cachedBehind))
            {
                unpushedCount = cachedAhead;
                behindCount = cachedBehind;
                ApplySyncState();
                return;
            }

            if (syncStateRefreshing)
            {
                // 正在统计的结果可能已经过期（例如刚推送完），标记一下，结束后再来一次
                syncStateRefreshPending = true;
                return;
            }

            syncStateRefreshing = true;
            int epoch = GitBackend.SyncCacheEpoch;

            System.Threading.Tasks.Task.Run(() =>
            {
                int ahead;
                int behind;
                try
                {
                    GitBackend.GetSyncCounts(out ahead, out behind);
                }
                catch (Exception)
                {
                    ahead = 0;
                    behind = 0;
                }

                EnqueueSyncStateApply(ahead, behind, epoch);
            });
        }

        /// <summary>把后台统计结果排进主线程队列，等下一次编辑器更新时再改界面。</summary>
        /// <param name="ahead">本地领先的提交数</param>
        /// <param name="behind">本地落后的提交数</param>
        /// <param name="epoch">开始统计时的缓存世代号</param>
        private void EnqueueSyncStateApply(int ahead, int behind, int epoch)
        {
            mainThreadQueue.Enqueue(() =>
            {
                if (this == null) return;

                syncStateRefreshing = false;

                // 统计期间缓存已被作废（例如刚推送完），丢掉这次过期结果
                if (epoch != GitBackend.SyncCacheEpoch)
                {
                    RefreshSyncState();
                    return;
                }

                unpushedCount = ahead;
                behindCount = behind;
                ApplySyncState();

                if (syncStateRefreshPending)
                {
                    syncStateRefreshPending = false;
                    RefreshSyncState();
                }
            });
        }

        /// <summary>在主线程消化后台回调；编辑器失焦时也会执行。</summary>
        private void PumpMainThreadQueue()
        {
            Action action;
            while (mainThreadQueue.TryDequeue(out action))
            {
                action();
            }
        }

        /// <summary>根据是否有远程、待推送与待拉取的提交数，更新提交按钮文案、推送 / 拉取按钮与提示行。</summary>
        private void ApplySyncState()
        {
            if (commitButton == null || pushButton == null || pullButton == null || syncHintLabel == null) return;

            bool noRemote = unpushedCount < 0;
            commitButton.text = noRemote ? "提交（仅本地）" : "提交并同步";
            commitButton.tooltip = noRemote
                ? "尚未设置远程地址，只提交选中的文件到本地仓库，不会推送。"
                : "提交选中的文件，拉取远程更新后推送到远程仓库。";

            pushButton.text = unpushedCount > 0 ? $"推送 ({unpushedCount})" : "推送";
            pushButton.style.display = unpushedCount > 0 && !hasConflict ? DisplayStyle.Flex : DisplayStyle.None;

            pullButton.text = behindCount > 0 ? $"拉取 ({behindCount})" : "拉取";
            pullButton.style.display = behindCount > 0 && !hasConflict ? DisplayStyle.Flex : DisplayStyle.None;

            string hint;
            if (noRemote)
            {
                hint = "尚未设置远程地址，提交只会保存在本地。可点「设置」填写远程地址。";
            }
            else if (behindCount > 0 && unpushedCount > 0)
            {
                hint = $"远程有 {behindCount} 个新提交，本地有 {unpushedCount} 个提交待推送。建议先「拉取」，再「推送」。";
            }
            else if (behindCount > 0)
            {
                hint = $"远程有 {behindCount} 个新提交，点「拉取」更新到本地。";
            }
            else if (unpushedCount > 0)
            {
                hint = $"有 {unpushedCount} 个提交还没推送到远程，点「推送」上传。";
            }
            else
            {
                hint = string.Empty;
            }

            syncHintLabel.text = hint;
            syncHintLabel.style.display = hint.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }
        private void RefreshOpenedViews()
        {
            // Move to main thread
            EditorApplication.delayCall += () =>
            {
                AssetDatabase.Refresh();

                // Try refresh opened prefab
                var openedPrefab = PrefabStageUtility.GetCurrentPrefabStage();
                if (openedPrefab != null)
                {
                    GitLogger.Log("Refreshing opened prefab");
                    AssetDatabase.OpenAsset(PrefabStageUtility.GetCurrentPrefabStage());
                    return; // Exit after refreshing prefab
                }

                // Try refresh opened scene
                var currentScene = SceneManager.GetActiveScene();
                GitLogger.Log($"Refreshing opened scene: {currentScene}");
                EditorSceneManager.OpenScene(currentScene.path);
            };
        }

        private void ShowReconnectWindow()
        {
            GitLogger.Log("ShowReconnectWindow Shown");

            // Check if UI elements are initialized
            if (root == null || reconnectView == null)
            {
                GitLogger.LogWarning("UI elements not initialized yet in ShowReconnectWindow");
                return;
            }

            connectGitView.style.display = DisplayStyle.None;
            checkingProjectStatusView.style.display = DisplayStyle.None;
            connectTryAgainView.style.display = DisplayStyle.None;
            connectedView.style.display = DisplayStyle.None;
            reconnectView.style.display = DisplayStyle.Flex;
            playModeView.style.display = DisplayStyle.None;

            reconnectButton = root.Q<Button>("ReconnectToGit");

            reconnectButton.SetEnabled(true);

            reconnectButton.clickable.clicked -= PluginInitializer.StartConnection;
            reconnectButton.clickable.clicked += () =>
            {
                PluginInitializer.TryAgainConnection();
                reconnectButton.SetEnabled(false);
            };
        }

        private void ShowPlayModeWindow()
        {
            GitLogger.Log("ShowPlayModeWindow Shown");

            // Check if UI elements are initialized
            if (root == null || playModeView == null)
            {
                GitLogger.LogWarning("UI elements not initialized yet in ShowPlayModeWindow");
                return;
            }

            connectGitView.style.display = DisplayStyle.None;
            checkingProjectStatusView.style.display = DisplayStyle.None;
            connectTryAgainView.style.display = DisplayStyle.None;
            connectedView.style.display = DisplayStyle.None;
            reconnectView.style.display = DisplayStyle.None;
            playModeView.style.display = DisplayStyle.Flex;
        }

        private void Refresh()
        {
            loadingImg.style.display = DisplayStyle.Flex;
            refreshImg.style.display = DisplayStyle.None;

            // 手动刷新时也去远程看一眼有没有新提交，不受 5 分钟间隔限制
            GitBackend.InvalidateFetchTimer();
            CLIWrapper.Status();
            ChangingUIInProgress(false);
            ChangingIndRefreshButton(false);

            // In case the state is holding previous values (e.g. due to pushing the progress), clear it
            commandIncomplete = false;
            cacheProcessingLabel = "";
        }

        private void Disconnect()
        {
            PluginInitializer.StopConnectionExt();
            ShowConnectWindow();
        }

        private void Help()
        {
            Application.OpenURL(helpUrl);
        }

        private void ConnectToGit()
        {
            GitLogger.Log("ConnectToGit");

            if (!ValidatingGit())
            {
                return;
            }

            if (PluginInitializer.IsConnected)
            {
                GitLogger.LogWarning("Already connected.");
            }
            else
            {
                PluginInitializer.StartConnection();
                connectToGit.text = "正在连接…";
                connectToGit.SetEnabled(false);
            }
        }

        private bool ValidatingGit()
        {
            if (GitChecker.IsGitInstalled())
            {
                return true;
            }

            descriptionConnectWin.text = validatingDescription;

            return false;
        }

        private void ChangingUIInProgress(bool flag)
        {
            if (allButton == null) return;
            allButton.SetEnabled(flag);
            noneButton.SetEnabled(flag);
            disconnectButton.SetEnabled(flag);
            SetCommitFieldsEnabled(flag);
            commitButton.SetEnabled(flag);
            revertButton.SetEnabled(flag);
            pushButton?.SetEnabled(flag);
            pullButton?.SetEnabled(flag);
            // 「请暂时不要编辑文件」：操作开始时显示，结束时一定要隐藏。
            // 注意 SettingStateToNormal 会先把 inProcess 置为 false 再调用本方法，
            // 所以「恢复」方向（flag=true）不能再依赖 inProcess，否则提示会一直留在界面上。
            // 而「禁用」方向只有真正在提交/还原/推送时才显示，单纯的刷新不显示。
            if (flag)
            {
                editWarningLabel.style.display = DisplayStyle.None;
            }
            else if (inProcess)
            {
                editWarningLabel.style.display = DisplayStyle.Flex;
            }

            treeView.style.opacity = flag ? 1 : 0.3f;
            treeView.SetEnabled(flag);
        }

        private void ChangingIndRefreshButton(bool flag)
        {
            if (refreshButton == null) return;
            refreshButton.SetEnabled(flag);
        }

        IEnumerator DelayedExecution(float delayInSeconds)
        {
            yield return new EditorWaitForSeconds(delayInSeconds);
            if (processingTextLabel == null) yield break;
            processingTextLabel.style.color = Color.white;
            processingTextLabel.text = "";
            hasError = false;
        }

        IEnumerator DelayedStatus(float delayInSeconds)
        {
            yield return new EditorWaitForSeconds(delayInSeconds);
            CLIWrapper.Status();
        }

        private void CheckConflictedFiles()
        {
            CLIStatus status = DataManager.GetStatus();

            if (status == null)
            {
                return;
            }

            hasConflict = false;

            // Check staged files for conflicts
            if (status.Staged != null)
            {
                foreach (var fileStatus in status.Staged.Values)
                {
                    if (fileStatus == "C") hasConflict = true;
                }
            }

            // Check not staged files for conflicts
            if (status.NotStaged != null && !hasConflict)
            {
                foreach (var fileStatus in status.NotStaged.Values)
                {
                    if (fileStatus == "C") hasConflict = true;
                }
            }

            if (hasConflict)
            {
                ChangingUIInProgress(false);
                commitSummaryField.style.display = DisplayStyle.None;
                commitDescriptionField.style.display = DisplayStyle.None;
                connectedOpenFolderButton.style.display = DisplayStyle.Flex;
                commitButton.style.display = DisplayStyle.None;
                revertButton.style.display = DisplayStyle.None;
                pushButton.style.display = DisplayStyle.None;
                pullButton.style.display = DisplayStyle.None;
                noticeLable.style.display = DisplayStyle.None;
                conflictLable.style.display = DisplayStyle.Flex;
                spinnerImg.style.display = DisplayStyle.None;
            }
            else
            {
                SettingStateToNormal();
            }
        }

        private void StartSpinnerAnimation()
        {
            if (spinnerImg == null)
            {
                GitLogger.LogError("Spinner image not found!");
                return;
            }

            spinnerImg.style.display = DisplayStyle.Flex;

            if (gifFrames.Count == 0)
            {
                // Load frames from folder
                LoadGifFrames("Packages/cn.iowen.iounitygit/Editor/IoUnityGit/UI/Spinner");
            }

            // Start animation loop
            EditorApplication.update += UpdateGifAnimation;
        }

        private void LoadGifFrames(string folderPath)
        {
            if (!Directory.Exists(folderPath))
            {
                GitLogger.LogError($"Folder not found: {folderPath}");
                return;
            }

            string[] framePaths = Directory.GetFiles(folderPath, "*.png");
            gifFrames = framePaths.Select(AssetDatabase.LoadAssetAtPath<Texture2D>).ToList();
        }

        private void UpdateGifAnimation()
        {
            if (gifFrames == null || gifFrames.Count == 0) return;

            if (EditorApplication.timeSinceStartup - lastFrameTime > frameRate)
            {
                lastFrameTime = EditorApplication.timeSinceStartup;
                currentFrame = (currentFrame + 1) % gifFrames.Count;

                // Apply the current frame as the spinner's background
                spinnerImg.style.backgroundImage = new StyleBackground(gifFrames[currentFrame]);
            }
        }

        private void StopSpinnerAnimation()
        {
            if (spinnerImg == null) return;
            spinnerImg.style.display = DisplayStyle.None;
            EditorApplication.update -= UpdateGifAnimation;
        }

        private void OnTreeItemContextClick(ContextClickEvent evt)
        {
            var element = evt.currentTarget as VisualElement;
            if (element?.userData is not ProjectData itemData)
                return;

            // Skip context menu for deleted files
            if (itemData.Status == "D")
                return;

            evt.StopPropagation();

            var menu = new GenericMenu();

            // 在系统文件管理器中显示
            menu.AddItem(new GUIContent("在资源管理器中显示"), false, () =>
            {
                var fullPath = Path.GetFullPath(itemData.Path);
                EditorUtility.RevealInFinder(fullPath);
            });

            // "Show in Unity" - only for files
            if (!itemData.IsDirectory)
            {
                menu.AddItem(new GUIContent("在 Unity 中定位"), false, () =>
                {
                    try
                    {
                        var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(itemData.Path);
                        if (asset != null)
                        {
                            EditorGUIUtility.PingObject(asset);
                        }
                    }
                    catch (Exception ex)
                    {
                        GitLogger.LogError($"Failed to show in Unity: {ex.Message}");
                    }
                });
            }

            menu.ShowAsContext();
        }
    }
}