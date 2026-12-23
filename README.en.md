# ioUnityGit

[简体中文](README.md) · **English**

[![Unity](https://img.shields.io/badge/Unity-2021.3%2B-black?logo=unity)](https://unity.com)
[![License](https://img.shields.io/badge/license-MIT-blue)](LICENSE.md)
[![GitHub](https://img.shields.io/badge/GitHub-ioUnityGit-181717?logo=github)](https://github.com/owen0o0/ioUnityGit)

A lightweight Git panel inside the Unity Editor. It calls the system `git` directly, with **no external app required**. Review changes, commit, sync, and revert without leaving Unity.

## Features

- Change tree with checkboxes. `.meta` files are grouped with their assets, and folders can be collapsed or expanded. Orphan `.meta` files whose asset is ignored are hidden.
- Commit message matches GitHub: **summary (required)** + **description (optional)**.
- Commit and sync: commit selected files → `pull --rebase --autostash` → `push`. With no remote, the button reads **Commit (local only)**.
- Push: when local commits have not been pushed, a **Push** button shows the count.
- Pull: when someone else updates the remote, the panel shows how many new commits are waiting and offers a **Pull** button. It checks in the background every 5 minutes, and the refresh button checks immediately.
- Revert: untracked files are deleted, newly added files are removed from the index, and tracked files are restored to `HEAD`.
- Settings window (**Window ▸ ioUnityGit Settings**): one-click `git init` (can create a Unity `.gitignore`), author info, remote URL, HTTPS token, and connection test.
- Status icons in the Project window: added, modified, outdated, conflict. Folders that contain changes show the same hint.
- Status refreshes automatically, with debounce, when the window comes to the foreground or assets change.
- Checks for plugin updates automatically. Projects installed from a git URL can update from the settings window.

## Install

In Unity, open **Window ▸ Package Manager**, click **+ ▸ Add package from git URL...**, and enter:

```text
https://github.com/owen0o0/ioUnityGit.git
```

Or add this to `dependencies` in `Packages/manifest.json`:

```json
"cn.iowen.iounitygit": "https://github.com/owen0o0/ioUnityGit.git"
```

Git must be installed. Append a tag such as `#1.4.0` to pin a version.

## Usage

1. Install Git and make sure `git` is on the system `PATH`.
2. Open **Window ▸ ioUnityGit**. If the project is not a Git repository yet, click **Initialize Repository** and finish setup, remote URL, and authentication (HTTPS token or SSH key) in the settings window. If the repository already exists, click **Connect**.
3. Select files, enter a summary (description is optional), and click **Commit & Sync**. With no remote, the button reads **Commit (local only)**. When commits are waiting to be pushed, a **Push** button appears beside it.

## Limitations

- File locking is not supported.
- If sync hits a conflict, the plugin runs `rebase --abort` and logs the error in the Console. Resolve the conflict with the command line or another Git tool.
- The outdated icon is based on the last `git fetch`. The plugin fetches in the background every 5 minutes.
- Authentication is handled by Git itself (credential manager or SSH key). Background operations never open a terminal prompt.

## Debug

Set `EnableLogging` to `true` in `Editor/IoUnityGit/Scripts/Logger/GitLogger.cs` for verbose logs.
Failed git commands are always written to the Console as `[Git] ...`.

## License

MIT. See [LICENSE.md](LICENSE.md). The UI is derived from an MIT-licensed plugin by Anchorpoint Software GmbH; their copyright notice is retained as required.
