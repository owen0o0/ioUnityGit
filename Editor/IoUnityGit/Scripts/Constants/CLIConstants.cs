using System.IO;
using UnityEditor;
using UnityEngine;
using IoUnityGit.Wrapper;

namespace IoUnityGit.Constants
{
    /// <summary>
    /// 路径与仓库位置的集中定义。
    /// 直接调用系统 git，这里集中定位 Unity 项目目录与 git 仓库根目录。
    /// </summary>
    public static class CLIConstants
    {
        private static readonly object cacheLock = new object();
        private static string projectDirectory;
        private static string workingDirectory;

        /// <summary>系统 git 可执行文件路径，未安装时为 null。</summary>
        public static string CLIPath => GitRunner.GitPath;

        /// <summary>
        /// Unity 项目根目录（Assets 的上一级）。
        /// 在主线程的域重载阶段缓存，之后可以在后台线程安全读取。
        /// </summary>
        public static string ProjectDirectory
        {
            get
            {
                lock (cacheLock)
                {
                    if (projectDirectory == null)
                    {
                        projectDirectory = Directory.GetParent(Application.dataPath).FullName;
                    }

                    return projectDirectory;
                }
            }
        }

        /// <summary>
        /// git 仓库根目录。从 Unity 项目目录向上查找 .git，找不到时退回到项目目录。
        /// 其它脚本用「项目目录 - 仓库根目录」的前缀关系换算提交路径，所以这里必须与项目目录同源。
        /// </summary>
        public static string WorkingDirectory
        {
            get
            {
                lock (cacheLock)
                {
                    if (workingDirectory == null)
                    {
                        workingDirectory = FindRepositoryRoot(ProjectDirectory) ?? ProjectDirectory;
                    }

                    return workingDirectory;
                }
            }
        }

        /// <summary>清除目录缓存，让下一次读取重新探测（例如用户刚执行了 git init）。</summary>
        public static void ResetCache()
        {
            lock (cacheLock)
            {
                workingDirectory = null;
            }
        }

        /// <summary>在主线程缓存项目目录，之后后台线程读取时不再访问 Unity API。</summary>
        [InitializeOnLoadMethod]
        private static void CacheProjectDirectory()
        {
            lock (cacheLock)
            {
                projectDirectory = Directory.GetParent(Application.dataPath).FullName;
                workingDirectory = null;
            }
        }

        /// <summary>从起始目录逐级向上查找包含 .git（目录或 worktree 文件）的目录。</summary>
        /// <param name="startPath">起始目录</param>
        /// <returns>仓库根目录；未找到返回 null</returns>
        private static string FindRepositoryRoot(string startPath)
        {
            string current = startPath;
            while (!string.IsNullOrEmpty(current))
            {
                string dotGit = Path.Combine(current, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    return current;
                }

                current = Directory.GetParent(current)?.FullName;
            }

            return null;
        }
    }
}
