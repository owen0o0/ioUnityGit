using System.Collections.Generic;

namespace IoUnityGit.Parser
{
    /// <summary>
    /// Represents the repository status read from git.
    /// </summary>
    [System.Serializable]
    public class CLIStatus
    {
        public string CurrentBranch; // Name of the current git branch

        public Dictionary<string, string> Staged; // Files staged for commit

        public Dictionary<string, string> NotStaged; // Files not yet staged

        public Dictionary<string, string> LockedFiles; // Files currently locked and the user who locked them

        public List<string> OutdatedFiles; // Files that are outdated and need sync
    }

    /// <summary>
    /// Represents the progress status during a long-running CLI operation.
    /// </summary>
    [System.Serializable]
    public class CLIProgressStatus
    {
        public string ProgressText; // Description of the current progress
    }

    /// <summary>
    /// Represents a user returned from the CLI.
    /// </summary>
    [System.Serializable]
    public class CLIUser
    {
        public string Id;

        public string Email;

        public string Name;

        public string Picture;

        public string Level;

        public string Pending;

        public string Current;
    }

    /// <summary>
    /// Represents an individual locked file and its associated locker email.
    /// </summary>
    [System.Serializable]
    public class CLILockFile
    {
        public string filePath; // Path of the locked file
        public string email; // Email of the user who locked the file
    }

    /// <summary>
    /// Represents a log entry from git history.
    /// </summary>
    [System.Serializable]
    public class CLILogFile
    {
        public string CommitHash; // Hash of the commit
        public string Author; // Author of the commit
        public long Date; // Timestamp of the commit
        public string Message; // Commit message
    }

    /// <summary>
    /// Represents an error response from the CLI.
    /// </summary>
    [System.Serializable]
    public class CLIError
    {
        public string Error; // Error message
    }
}