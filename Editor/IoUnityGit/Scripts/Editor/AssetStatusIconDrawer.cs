using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using IoUnityGit.Parser;
using IoUnityGit.Constants;
using IoUnityGit.Events;
using IoUnityGit.Wrapper;

namespace IoUnityGit.Editor
{
    /// <summary>
    /// Handles drawing status icons (e.g., modified, added, locked, outdated) directly in Unity’s Project window
    /// 根据 git 状态数据绘制。
    /// This includes optimistic updates, conflict detection, lock awareness, and async user avatar support.
    /// </summary>
    [InitializeOnLoad]
    public class AssetStatusIconDrawer
    {
        private static Dictionary<string, string> stagedFiles;
        private static Dictionary<string, string> notStagedFiles;
        private static Dictionary<string, string> lockedFiles;
        private static HashSet<string> outdatedFiles;

        /// <summary>文件夹提交路径 → 由其内部改动汇总出的状态码。</summary>
        private static Dictionary<string, string> folderStatus;

        /// <summary>状态图标 GUID → 已加载的贴图，避免每帧反复 LoadAsset。</summary>
        private static readonly Dictionary<string, Texture2D> iconTextures = new Dictionary<string, Texture2D>();

        /// <summary>Project 窗口 GUID → 路径缓存，状态刷新后清空。</summary>
        private static readonly Dictionary<string, CachedProjectItem> projectItems =
            new Dictionary<string, CachedProjectItem>();

        /// <summary>本轮状态里已经解析过图标的提交路径。</summary>
        private static readonly HashSet<string> resolvedIconPaths = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Project 窗口条目的路径缓存。</summary>
        private struct CachedProjectItem
        {
            public string AssetPath;
            public string CommitPath;
            public bool IsFolder;
        }

        private const string addIcon = "2354d2ae9e6644355b13247fe7bcf803";
        private const string modifyIcon = "f0d42548e9ac042fe8debb31f645886d";
        private const string lockMeIcon = "2b87ed061126442709ab8f989fdf1783";
        private const string outdatedIcon = "952dff34c8a314eebbaecdab2e41d89e";
        private const string conflictIcon = "5b2f35ebbd6964f6da7714f1096d5ff3";
        private const string modifiedOutdatedIcon = "92a029a406112a040ab98b0df6ac7cd7";
        private const string fallbackIcon = "813203bb4c32349fa8d051a2183c2ae1";

        private static string rootRelativePath;

        /// <summary>状态已更新、等待主线程刷新图标缓存。</summary>
        private static volatile bool statusDirty;

        static AssetStatusIconDrawer()
        {
            // Register a handler to draw status icons in the Unity Project window
            EditorApplication.projectWindowItemOnGUI += OnProjectWindowItemOnGUI;
            GitEvents.OnStatusUpdated += OnStatusUpdated;

            // 域重载后状态可能已经就绪，先同步一次，避免错过此前的刷新事件
            RefreshStatusData();

            // Continuously access the PersistentReferences to keep them alive
            EditorApplication.update += KeepReferencesAlive;
        }

        private static void OnProjectWindowItemOnGUI(string guid, Rect selectionRect)
        {
            // 插件未连接时不绘制
            if (!PluginInitializer.IsConnected)
            {
                return;
            }

            // 状态已就绪但缓存还没建好时，绘制前补一次
            if (stagedFiles == null && notStagedFiles == null && DataManager.GetStatus() != null)
            {
                RefreshStatusData();
            }

            CachedProjectItem item = GetCachedProjectItem(guid);
            if (string.IsNullOrEmpty(item.AssetPath))
            {
                return;
            }

            // 本轮已经解析过：直接画缓存，不再查 git 状态或重新加载贴图
            if (!resolvedIconPaths.Contains(item.CommitPath))
            {
                IconCache.Icons.TryGetValue(item.CommitPath, out var existingIcon);

                if (item.IsFolder)
                {
                    CacheIconForFolder(item.CommitPath);
                }
                else
                {
                    CacheIconForCommitPath(item.CommitPath);
                }

                IconCache.Icons.TryGetValue(item.CommitPath, out var latestIcon);
                resolvedIconPaths.Add(item.CommitPath);

                if (existingIcon != latestIcon)
                {
                    IconCache.Icons[item.CommitPath] = latestIcon;
                    EditorApplication.RepaintProjectWindow();
                }
            }

            if (IconCache.Icons.TryGetValue(item.CommitPath, out var icon) && icon != null)
            {
                GUI.DrawTexture(GetIconRect(selectionRect, item.IsFolder), icon);
            }
        }

        /// <summary>读取或建立 Project 窗口条目的路径缓存。</summary>
        /// <param name="guid">资源 GUID</param>
        /// <returns>缓存的路径信息；无效 GUID 时 AssetPath 为空</returns>
        private static CachedProjectItem GetCachedProjectItem(string guid)
        {
            if (projectItems.TryGetValue(guid, out var cached))
            {
                return cached;
            }

            string path = AssetDatabase.GUIDToAssetPath(guid);
            var item = new CachedProjectItem
            {
                AssetPath = path,
                CommitPath = string.IsNullOrEmpty(path) ? null : GetCommitPath(path),
                IsFolder = !string.IsNullOrEmpty(path) && AssetDatabase.IsValidFolder(path)
            };
            projectItems[guid] = item;
            return item;
        }

        /// <summary>按 Project 窗口布局计算状态图标的绘制区域。</summary>
        /// <param name="selectionRect">当前条目的绘制矩形</param>
        /// <param name="isFolder">是否为文件夹</param>
        /// <returns>图标矩形</returns>
        private static Rect GetIconRect(Rect selectionRect, bool isFolder)
        {
            // 文件夹在双栏左侧是矮行，图标靠右垂直居中，避免挡住名称
            if (isFolder && selectionRect.height <= 20f)
            {
                const float folderIconSize = 12f;
                return new Rect(
                    selectionRect.xMax - folderIconSize - 2f,
                    selectionRect.y + (selectionRect.height - folderIconSize) * 0.5f,
                    folderIconSize,
                    folderIconSize
                );
            }

            float bottomPadding = IsOneColumnLayout(selectionRect) ? 0f : 14f;
            float sidePadding = IsOneColumnLayout(selectionRect) ? 8f : 0f;
            const float iconSize = 16f;
            return new Rect(
                selectionRect.x + selectionRect.width - iconSize - sidePadding,
                selectionRect.y + selectionRect.height - iconSize - bottomPadding,
                iconSize,
                iconSize
            );
        }

        private static void CacheIconForCommitPath(string commitPath)
        {
            // 资源自身或对应 .meta 有改动时都要显示图标
            string status = GetCombinedFileStatus(commitPath);
            bool outdated = IsOutdated(commitPath);

            // Conflict status: show conflict icon
            if (status == "C")
            {
                CacheIcon(commitPath, LoadIcon(conflictIcon));
            }
            // Outdated file: show outdated or combined icon if also modified
            else if (outdated)
            {
                // File is both outdated and modified
                CacheIcon(commitPath, IsModifiedStatus(status) ? LoadIcon(modifiedOutdatedIcon) : LoadIcon(outdatedIcon));
            }
            // File is locked: show lock or avatar icon
            else if (lockedFiles != null && lockedFiles.TryGetValue(commitPath, out var lockingUserEmail))
            {
                string currentUserEmail = DataManager.GetCurrentUser()?.Email;
                if (!string.IsNullOrEmpty(currentUserEmail))
                {
                    if (string.Equals(lockingUserEmail, currentUserEmail, StringComparison.OrdinalIgnoreCase))
                    {
                        // Locked by current user
                        CacheIcon(commitPath, LoadIcon(lockMeIcon));
                    }
                    else
                    {
                        // Locked by someone else
                        var fallback = LoadIcon(fallbackIcon);
                        CacheIcon(commitPath, fallback);

                        // Fetch user picture asynchronously
                        DataManager.GetUserPicture(lockingUserEmail, (texture) =>
                        {
                            if (texture != null)
                            {
                                // Make persistent and update cache
                                texture = MakeTexturePersistent(texture);
                                CacheIcon(commitPath, texture);
                            }
                            else
                            {
                                // Keep fallback if no picture
                                CacheIcon(commitPath, fallback);
                            }
                            EditorApplication.RepaintProjectWindow();
                        });
                    }
                }
            }
            // Modified file: show modified icon
            else if (status == "M" || status == "D")
            {
                CacheIcon(commitPath, LoadIcon(modifyIcon));
            }
            // Added file: show added icon
            else if (status == "A")
            {
                CacheIcon(commitPath, LoadIcon(addIcon));
            }
        }

        /// <summary>根据文件夹内部改动的汇总状态缓存图标。</summary>
        /// <param name="commitPath">文件夹的提交路径</param>
        private static void CacheIconForFolder(string commitPath)
        {
            if (folderStatus == null || !folderStatus.TryGetValue(commitPath, out var status) || string.IsNullOrEmpty(status))
            {
                return;
            }

            if (status == "C")
            {
                CacheIcon(commitPath, LoadIcon(conflictIcon));
            }
            else if (status == "MO")
            {
                CacheIcon(commitPath, LoadIcon(modifiedOutdatedIcon));
            }
            else if (status == "O")
            {
                CacheIcon(commitPath, LoadIcon(outdatedIcon));
            }
            else if (status == "M")
            {
                CacheIcon(commitPath, LoadIcon(modifyIcon));
            }
            else if (status == "A")
            {
                CacheIcon(commitPath, LoadIcon(addIcon));
            }
        }

        /// <summary>读取资源自身与对应 .meta 合并后的状态。</summary>
        /// <param name="commitPath">资源的提交路径</param>
        /// <returns>状态码；没有改动时返回 null</returns>
        private static string GetCombinedFileStatus(string commitPath)
        {
            string assetStatus = GetFileStatus(commitPath);
            string metaStatus = GetFileStatus(commitPath + ".meta");
            return MergeStatus(assetStatus, metaStatus);
        }

        /// <summary>从暂存区和工作区读取单个路径的状态，工作区优先。</summary>
        /// <param name="commitPath">提交路径</param>
        /// <returns>状态码；没有改动时返回 null</returns>
        private static string GetFileStatus(string commitPath)
        {
            if (notStagedFiles != null && notStagedFiles.TryGetValue(commitPath, out var notStagedStatus))
            {
                return notStagedStatus;
            }

            if (stagedFiles != null && stagedFiles.TryGetValue(commitPath, out var stagedStatus))
            {
                return stagedStatus;
            }

            return null;
        }

        /// <summary>资源或其 .meta 是否落后于远程。</summary>
        /// <param name="commitPath">资源的提交路径</param>
        /// <returns>过期返回 true</returns>
        private static bool IsOutdated(string commitPath)
        {
            return outdatedFiles != null
                && (outdatedFiles.Contains(commitPath) || outdatedFiles.Contains(commitPath + ".meta"));
        }

        /// <summary>状态是否表示内容已改（修改或删除）。</summary>
        /// <param name="status">状态码</param>
        /// <returns>修改或删除返回 true</returns>
        private static bool IsModifiedStatus(string status)
        {
            return status == "M" || status == "D";
        }

        /// <summary>合并两个状态，冲突优先于修改，修改优先于新增。</summary>
        /// <param name="left">第一个状态码</param>
        /// <param name="right">第二个状态码</param>
        /// <returns>合并后的状态码</returns>
        private static string MergeStatus(string left, string right)
        {
            return StatusPriority(left) >= StatusPriority(right) ? left : right;
        }

        /// <summary>状态优先级，数值越大越需要优先显示。</summary>
        /// <param name="status">状态码</param>
        /// <returns>优先级</returns>
        private static int StatusPriority(string status)
        {
            switch (status)
            {
                case "C": return 5;
                case "MO": return 4;
                case "O": return 3;
                case "M":
                case "D": return 2;
                case "A": return 1;
                default: return 0;
            }
        }

        private static void CacheIcon(string key, Texture2D icon)
        {
            if (icon == null) return;
            icon.hideFlags = HideFlags.DontUnloadUnusedAsset | HideFlags.HideAndDontSave;
            IconCache.Icons[key] = icon;
            if (!IconCache.PersistentReferences.Contains(icon))
            {
                IconCache.PersistentReferences.Add(icon);
            }
        }

        private static Texture2D LoadIcon(string GUID)
        {
            if (iconTextures.TryGetValue(GUID, out var cached) && cached != null)
            {
                return cached;
            }

            string assetPath = AssetDatabase.GUIDToAssetPath(GUID);
            Texture2D tex = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
            if (tex != null)
            {
                iconTextures[GUID] = tex;
            }

            return tex;
        }

        private static Texture2D MakeTexturePersistent(Texture2D original)
        {
            // Do not recreate the texture. Just set hideFlags.
            if (original != null)
            {
                original.hideFlags = HideFlags.DontUnloadUnusedAsset | HideFlags.HideAndDontSave;
            }
            return original;
        }

        private static void OnStatusUpdated()
        {
            // 状态读取在后台线程完成，这里只做标记，避免在后台线程调用 Unity API
            statusDirty = true;
        }

        private static void RefreshStatusData()
        {
            CLIStatus status = DataManager.GetStatus();

            if (status != null)
            {
                stagedFiles = status.Staged;
                notStagedFiles = status.NotStaged;
            }

            // Always get the latest lock files directly from DataManager
            // This ensures we get updates from both Status commands and lock/unlock messages
            lockedFiles = DataManager.GetLockList();
            outdatedFiles = DataManager.GetOutdatedFiles();

            projectItems.Clear();
            resolvedIconPaths.Clear();

            if (status != null)
            {
                RebuildFolderStatus();

                // Combine all known updated file keys
                var updatedFiles = new HashSet<string>();
                if (stagedFiles != null)
                    updatedFiles.UnionWith(stagedFiles.Keys);
                if (notStagedFiles != null)
                    updatedFiles.UnionWith(notStagedFiles.Keys);
                if (lockedFiles != null)
                    updatedFiles.UnionWith(lockedFiles.Keys);
                if (outdatedFiles != null)
                    updatedFiles.UnionWith(outdatedFiles);
                if (folderStatus != null)
                    updatedFiles.UnionWith(folderStatus.Keys);

                // .meta 的改动会显示在对应资源上，资源路径也要留在缓存里
                AddMetaBaseKeys(updatedFiles);

                // Find icons that should be removed from cache
                var keysToRemove = new List<string>();

                foreach (var key in IconCache.Icons.Keys)
                {
                    if (!updatedFiles.Contains(key))
                    {
                        keysToRemove.Add(key);
                    }
                }

                // Remove outdated icons from cache and reference list
                foreach (var key in keysToRemove)
                {
                    if (IconCache.Icons.TryGetValue(key, out var tex))
                    {
                        IconCache.PersistentReferences.Remove(tex);
                    }
                    IconCache.Icons.Remove(key);
                }
            }
            else
            {
                // Only clear staged/not staged files when status is null
                // Locked files and outdated files are managed independently
                stagedFiles = null;
                notStagedFiles = null;
                folderStatus = null;
                projectItems.Clear();
                resolvedIconPaths.Clear();
                IconCache.PersistentReferences.Clear();
                IconCache.Icons.Clear();
            }
        }

        /// <summary>把 .meta 路径对应的资源路径补进集合，避免只改 meta 时图标被清掉。</summary>
        /// <param name="keys">需要保留图标的路径集合</param>
        private static void AddMetaBaseKeys(HashSet<string> keys)
        {
            var extras = new List<string>();
            foreach (string path in keys)
            {
                if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && path.Length > 5)
                {
                    extras.Add(path.Substring(0, path.Length - 5));
                }
            }

            foreach (string path in extras)
            {
                keys.Add(path);
            }
        }

        /// <summary>根据当前改动文件，汇总每个祖先文件夹应显示的状态。</summary>
        private static void RebuildFolderStatus()
        {
            folderStatus = new Dictionary<string, string>(StringComparer.Ordinal);

            CollectFolderStatus(stagedFiles);
            CollectFolderStatus(notStagedFiles);

            if (outdatedFiles != null)
            {
                foreach (string path in outdatedFiles)
                {
                    ApplyPathToFolders(path, "O");
                }
            }
        }

        /// <summary>把一组文件状态汇总到祖先文件夹。</summary>
        /// <param name="files">路径到状态码的字典</param>
        private static void CollectFolderStatus(Dictionary<string, string> files)
        {
            if (files == null) return;

            foreach (var kv in files)
            {
                ApplyPathToFolders(kv.Key, kv.Value);
            }
        }

        /// <summary>把单个改动路径的状态写到它的祖先文件夹上。</summary>
        /// <param name="path">改动文件或 .meta 的提交路径</param>
        /// <param name="status">该路径的状态码</param>
        private static void ApplyPathToFolders(string path, string status)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(status)) return;

            string assetPath = StripMetaSuffix(path);
            string folderCode = ToFolderStatus(assetPath, status);

            // 文件夹自己的 .meta 变了，这个文件夹也要提示。
            // 文件的 .meta 写进表里也没关系：绘制文件时不会按文件夹状态取图标。
            if (!string.Equals(assetPath, path, StringComparison.Ordinal))
            {
                MergeFolderStatus(assetPath, folderCode);
            }

            int slash = assetPath.LastIndexOf('/');
            while (slash > 0)
            {
                string folder = assetPath.Substring(0, slash);
                MergeFolderStatus(folder, folderCode);
                slash = folder.LastIndexOf('/');
            }
        }

        /// <summary>把文件状态转换成文件夹提示用的状态码。</summary>
        /// <param name="assetPath">去掉 .meta 后的资源路径</param>
        /// <param name="status">原始状态码</param>
        /// <returns>文件夹状态码</returns>
        private static string ToFolderStatus(string assetPath, string status)
        {
            bool outdated = outdatedFiles != null
                && (outdatedFiles.Contains(assetPath) || outdatedFiles.Contains(assetPath + ".meta"));

            if (status == "O")
            {
                string local = GetCombinedFileStatus(assetPath);
                if (local == "C") return "C";
                return IsModifiedStatus(local) ? "MO" : "O";
            }

            if (status == "C") return "C";

            if (outdated)
            {
                return IsModifiedStatus(status) || status == "A" ? "MO" : "O";
            }

            if (status == "D") return "M";
            return status;
        }

        /// <summary>按优先级把状态合并进文件夹汇总表。</summary>
        /// <param name="folderPath">文件夹提交路径</param>
        /// <param name="status">待合并的状态码</param>
        private static void MergeFolderStatus(string folderPath, string status)
        {
            if (folderStatus.TryGetValue(folderPath, out var existing))
            {
                folderStatus[folderPath] = MergeStatus(existing, status);
            }
            else
            {
                folderStatus[folderPath] = status;
            }
        }

        /// <summary>去掉路径末尾的 .meta。</summary>
        /// <param name="path">原始路径</param>
        /// <returns>资源路径</returns>
        private static string StripMetaSuffix(string path)
        {
            if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && path.Length > 5)
            {
                return path.Substring(0, path.Length - 5);
            }

            return path;
        }

        private static bool IsOneColumnLayout(Rect selectionRect)
        {
            // Heuristic to determine layout column mode for UI padding
            return selectionRect.width > 100;
        }

        private static string GetCommitPath(string path)
        {
            // 把资源路径转换成相对仓库根目录的提交路径
            EnsureRootRelativePath();

            string combinedPath = Path.Combine(rootRelativePath ?? string.Empty, path);
            string normalizedPath = combinedPath.Replace("\\", "/");
            return normalizedPath.TrimStart('/');
        }

        /// <summary>缓存项目目录相对仓库根目录的前缀。</summary>
        private static void EnsureRootRelativePath()
        {
            if (!string.IsNullOrEmpty(rootRelativePath)) return;

            string projectPath = Directory.GetParent(Application.dataPath).FullName;
            rootRelativePath = projectPath.Substring(CLIConstants.WorkingDirectory.Length).TrimStart(Path.DirectorySeparatorChar);
        }

        private static void KeepReferencesAlive()
        {
            // Prevent garbage collection of icon textures by maintaining persistent references
            if (!PluginInitializer.IsConnected)
            {
                return;
            }

            if (statusDirty)
            {
                statusDirty = false;
                RefreshStatusData();
                EditorApplication.RepaintProjectWindow();
            }

            foreach (var tex in IconCache.PersistentReferences) { }
        }

        // Trigger optimistic update of an asset icon to modified state
        public static void MarkAssetAsModified(string commitPath)
        {
            // optimisticUpdateKeys.Add(commitPath);
            CacheIcon(commitPath, LoadIcon(modifyIcon));

            // 保存后立刻给祖先文件夹打上修改标记，不必等下一次状态刷新
            if (folderStatus == null)
            {
                folderStatus = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            ApplyPathToFolders(commitPath, "M");
            resolvedIconPaths.Clear();
            EditorApplication.RepaintProjectWindow();
        }
    }
}
