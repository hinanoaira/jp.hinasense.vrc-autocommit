using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Hinasense.VRCAutoCommit.Editor
{
    public static class GitAutoCommit
    {
        private const string MenuEnabledKey = "Hinasense_VRCAutoCommit_Enabled";
        private const string LogPrefix = "[GitAutoCommit] ";

        public static bool IsEnabled
        {
            get => EditorPrefs.GetBool(MenuEnabledKey, true);
            set => EditorPrefs.SetBool(MenuEnabledKey, value);
        }

        [MenuItem("Tools/Git Auto Commit/Enabled", false, 1)]
        private static void ToggleEnabled()
        {
            IsEnabled = !IsEnabled;
        }

        [MenuItem("Tools/Git Auto Commit/Enabled", true)]
        private static bool ValidateToggleEnabled()
        {
            Menu.SetChecked("Tools/Git Auto Commit/Enabled", IsEnabled);
            return true;
        }

        [MenuItem("Tools/Git Auto Commit/Commit Now", false, 2)]
        public static void CommitNowMenu()
        {
            ExecuteCommit();
        }

        public static bool ExecuteCommit()
        {
            if (!IsEnabled)
            {
                Debug.Log(LogPrefix + "Skipped commit: Auto-commit is disabled.");
                return false;
            }

            try
            {
                // 未保存のアセットを保存
                AssetDatabase.SaveAssets();

                string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

                // git status 確認
                var statusResult = RunGitCommand(projectRoot, "status --porcelain");
                if (string.IsNullOrWhiteSpace(statusResult.Output) && string.IsNullOrWhiteSpace(statusResult.Error))
                {
                    Debug.Log(LogPrefix + "No changes detected to commit.");
                    return true;
                }

                // git add .
                var addResult = RunGitCommand(projectRoot, "add .", 180000); // 大容量アセット対応 (3分)
                if (addResult.ExitCode != 0)
                {
                    Debug.LogError(LogPrefix + $"Failed to git add: {addResult.Error}");
                    return false;
                }

                // コミットメッセージ生成 (YYYYMMDDhhmm)
                string commitMessage = DateTime.Now.ToString("yyyyMMddHHmm");

                // git commit -m "yyyyMMddHHmm"
                var commitResult = RunGitCommand(projectRoot, $"commit -m \"{commitMessage}\"", 180000);
                if (commitResult.ExitCode == 0)
                {
                    Debug.Log(LogPrefix + $"Committed successfully with message: \"{commitMessage}\"");
                    PushToOrigin(projectRoot);
                    return true;
                }
                else
                {
                    Debug.LogWarning(LogPrefix + $"git commit returned code {commitResult.ExitCode}: {commitResult.Output}\n{commitResult.Error}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + $"Exception during auto-commit: {ex.Message}\n{ex.StackTrace}");
                return false;
            }
        }

        private static bool PushToOrigin(string projectRoot)
        {
            try
            {
                // origin の設定状況を確認
                var remoteCheck = RunGitCommand(projectRoot, "remote get-url origin");
                bool hasOrigin = remoteCheck.ExitCode == 0 && !string.IsNullOrWhiteSpace(remoteCheck.Output);

                if (!hasOrigin)
                {
                    // repos/git.hns.jp/vrcavatars/{author}/{avatar} パスから author と avatar を抽出
                    string normalizedPath = projectRoot.Replace('\\', '/').TrimEnd('/');
                    var match = Regex.Match(normalizedPath, @"repos/git.hns.jp/vrcavatars/([^/]+)/([^/]+)", RegexOptions.IgnoreCase);

                    if (match.Success)
                    {
                        string author = match.Groups[1].Value;
                        string avatar = match.Groups[2].Value;
                        string remoteUrl = $"https://git.hns.jp/vrcavatars/{author}/{avatar}.git";

                        var addRemoteResult = RunGitCommand(projectRoot, $"remote add origin \"{remoteUrl}\"");
                        if (addRemoteResult.ExitCode != 0)
                        {
                            RunGitCommand(projectRoot, $"remote set-url origin \"{remoteUrl}\"");
                        }
                        Debug.Log(LogPrefix + $"Set origin remote to {remoteUrl}");
                        hasOrigin = true;
                    }
                    else
                    {
                        Debug.LogWarning(LogPrefix + $"Could not determine remote URL from path: {projectRoot}. Expected 'repos/vrcavatars/{{author}}/{{avatar}}'.");
                        return false;
                    }
                }

                // push の実行 (-u origin HEAD で現在のブランチをリモートの同名ブランチに追跡プッシュ)
                // 大容量アセットのプッシュに備えてタイムアウトは無制限 (-1) に設定
                Debug.Log(LogPrefix + "Pushing changes to origin (this may take a while for large assets)...");
                var pushResult = RunGitCommand(projectRoot, "push -u origin HEAD --progress", -1);
                if (pushResult.ExitCode == 0)
                {
                    Debug.Log(LogPrefix + "Pushed changes to origin successfully.");
                    return true;
                }
                else
                {
                    Debug.LogError(LogPrefix + $"Failed to push changes to origin: {pushResult.Error}\n{pushResult.Output}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + $"Exception during git push: {ex.Message}\n{ex.StackTrace}");
                return false;
            }
        }

        private static (int ExitCode, string Output, string Error) RunGitCommand(string workingDirectory, string arguments, int timeoutMs = 30000)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = psi };
            var output = new StringBuilder();
            var error = new StringBuilder();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) output.AppendLine(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null) error.AppendLine(e.Data);
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (timeoutMs > 0)
            {
                bool exited = process.WaitForExit(timeoutMs);
                if (!exited)
                {
                    try { process.Kill(); } catch { }
                    return (-1, output.ToString(), "Process timed out.");
                }
            }
            else
            {
                // timeoutMs <= 0 の場合は無制限待機
                process.WaitForExit();
            }

            // 非同期ストリームの読み取り完了を待機
            process.WaitForExit();

            return (process.ExitCode, output.ToString().Trim(), error.ToString().Trim());
        }
    }
}

