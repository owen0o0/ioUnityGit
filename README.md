# ioUnityGit

**简体中文** · [English](README.en.md)

[![Unity](https://img.shields.io/badge/Unity-2021.3%2B-black?logo=unity)](https://unity.com)
[![License](https://img.shields.io/badge/license-MIT-blue)](LICENSE.md)
[![GitHub](https://img.shields.io/badge/GitHub-ioUnityGit-181717?logo=github)](https://github.com/owen0o0/ioUnityGit)

Unity 编辑器内的轻量 Git 面板。**直接调用系统 `git`，不依赖任何外部程序**，可在编辑器里查看改动、提交、同步与还原。支持 Unity 2021.3 及以上。

## 功能

- 带复选框的改动文件树（自动合并 `.meta` 文件），文件夹可折叠 / 展开；对应资源已被忽略的孤儿 `.meta` 不会显示
- 提交信息与 GitHub 一致：**摘要（必填）** + **描述（可选）**
- 提交并同步：提交选中文件 → `pull --rebase --autostash` → `push`（没有远程时按钮显示为「提交（仅本地）」，只做本地提交）
- 推送：有未推送的提交时显示「推送」按钮，并提示待推送数量
- 拉取：别人更新了远程仓库时，提示「远程有 N 个新提交」，并显示「拉取」按钮（后台每 5 分钟自动检查，点刷新按钮会立即检查）
- 还原：未跟踪文件删除、新增文件移出版本库、已跟踪文件恢复为 HEAD 版本
- 仓库设置窗口（**Window ▸ ioUnityGit 设置**）：一键 `git init`（可生成 Unity 版 `.gitignore`）、设置提交者信息、远程地址、保存 HTTPS 访问令牌、测试连接
- Project 窗口中的状态图标（新增 / 修改 / 过期 / 冲突）；文件夹内有改动时，文件夹上也会显示对应提示
- 窗口回到前台、资源变化后自动（防抖）刷新状态
- 自动检查插件更新；通过 git URL 安装时可在设置窗口一键更新到最新版本

## 安装

在 Unity 中打开 **Window ▸ Package Manager**，点击左上角 **+ ▸ Add package from git URL...**，填入：

```text
https://github.com/owen0o0/ioUnityGit.git
```

也可以直接在 `Packages/manifest.json` 的 `dependencies` 中添加：

```json
"cn.iowen.iounitygit": "https://github.com/owen0o0/ioUnityGit.git"
```

需要本机已安装 git。可在地址末尾加 `#1.4.0` 锁定版本标签。

## 使用

1. 安装 Git，并确保 `git` 在系统 PATH 中。
2. 菜单 **Window ▸ ioUnityGit** 打开面板。项目还不是 Git 仓库时，点击「初始化仓库」，在设置窗口里完成初始化、远程地址与认证（HTTPS 令牌或 SSH 密钥）；已有仓库则直接点击「连接仓库」。
3. 勾选文件，填写摘要（可选填描述），点击「提交并同步」。没有远程地址时按钮会显示为「提交（仅本地）」。有未推送的提交时，旁边会出现「推送」按钮。

## 限制

- 不支持文件锁。
- 同步遇到冲突时会自动 `rebase --abort` 并在 Console 报错，请用命令行或其它 Git 工具处理。
- 「过期」图标依据上次 `git fetch` 的结果，插件每 5 分钟在后台自动 fetch 一次。
- 认证由 git 自身负责（凭据管理器 / SSH 密钥）；后台操作不会弹出终端输入框。

## 调试

在 `Editor/IoUnityGit/Scripts/Logger/GitLogger.cs` 中把 `EnableLogging` 设为 `true` 可输出详细日志。
git 命令失败的原因始终会输出到 Console（`[Git] ...`）。

## 许可

MIT，见 [LICENSE.md](LICENSE.md)。本项目的界面部分源自 Anchorpoint Software GmbH 的 MIT 许可插件，按协议保留其版权声明。
