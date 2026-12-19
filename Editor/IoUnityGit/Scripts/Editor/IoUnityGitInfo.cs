using UnityEditor.PackageManager;
using UnityEngine;

namespace IoUnityGit.Editor
{
    /// <summary>插件的版本号与版权信息，用于窗口右下角的页脚显示。</summary>
    public static class IoUnityGitInfo
    {
        /// <summary>项目主页。</summary>
        public const string HomeUrl = "https://github.com/owen0o0/ioUnityGit";

        private static string cachedVersion;

        /// <summary>插件版本号，读取自 package.json（通过 Package Manager 查询）。</summary>
        /// <returns>版本号；查询失败时返回空字符串</returns>
        public static string Version
        {
            get
            {
                if (cachedVersion == null)
                {
                    PackageInfo info = PackageInfo.FindForAssembly(typeof(IoUnityGitInfo).Assembly);
                    cachedVersion = info != null ? info.version : string.Empty;
                }

                return cachedVersion;
            }
        }

        /// <summary>页脚文字：名称、版本号与版权。</summary>
        /// <returns>例如「ioUnityGit v1.1.2  ·  © 2026 iowen」</returns>
        public static string FooterText
        {
            get
            {
                string version = string.IsNullOrEmpty(Version) ? string.Empty : " v" + Version;
                return $"ioUnityGit{version}  ·  © 2026 iowen";
            }
        }

        /// <summary>页脚的鼠标悬停提示：开源协议、来源声明与点击行为。</summary>
        public const string FooterTooltip =
            "MIT 协议开源。\n点击打开项目主页。";

        /// <summary>在浏览器中打开项目主页。</summary>
        public static void OpenHome()
        {
            Application.OpenURL(HomeUrl);
        }
    }
}
