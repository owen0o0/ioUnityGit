using IoUnityGit.Constants;
using UnityEditor;

namespace IoUnityGit.Wrapper
{
    /// <summary>
    /// 环境检查工具。
    /// 环境检查：
    /// 是否安装了 git，以及在资源管理器中打开仓库目录。
    /// </summary>
    public static class GitChecker
    {
        /// <summary>系统里是否能找到可用的 git（找不到时会重新探测一次，方便用户刚装完 git 后重试）。</summary>
        /// <returns>git 可用返回 true</returns>
        public static bool IsGitInstalled()
        {
            if (GitRunner.IsGitAvailable()) return true;

            GitRunner.ResetDetection();
            return GitRunner.IsGitAvailable();
        }

        /// <summary>在系统文件管理器中打开仓库根目录。</summary>
        public static void OpenRepositoryFolder()
        {
            EditorUtility.RevealInFinder(CLIConstants.WorkingDirectory);
        }
    }
}
