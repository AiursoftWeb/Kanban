using System.Diagnostics;
using System.Reflection;
using Aiursoft.AgentExam.Core.Models;

namespace Aiursoft.Kanban.ExamRunner.Execution;

public static class GitMetadataResolver
{
    public static GitMetadata? Resolve()
    {
        var commit = RunGit("rev-parse", "HEAD");
        if (IsHexCommit(commit))
        {
            var branch = RunGit("symbolic-ref", "--short", "HEAD");
            var status = RunGit("status", "--porcelain");
            return new GitMetadata(
                commit!,
                string.IsNullOrWhiteSpace(branch) ? null : branch,
                status != null ? status.Length > 0 : null);
        }

        var assemblyCommit = ReadAssemblyCommit(typeof(Startup).Assembly)
            ?? ReadAssemblyCommit(typeof(GitMetadataResolver).Assembly);
        if (IsHexCommit(assemblyCommit))
        {
            return new GitMetadata(assemblyCommit!);
        }

        var envCommit = (Environment.GetEnvironmentVariable("CI_COMMIT_SHA")
            ?? Environment.GetEnvironmentVariable("GITHUB_SHA"))?.Trim();
        return IsHexCommit(envCommit) ? new GitMetadata(envCommit!) : null;
    }

    internal static string? ReadAssemblyCommit(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }
        var plus = version.IndexOf('+');
        if (plus < 0 || plus + 1 >= version.Length)
        {
            return null;
        }
        var suffix = version[(plus + 1)..].Trim();
        var dot = suffix.IndexOf('.');
        return dot > 0 ? suffix[..dot] : suffix;
    }

    internal static string? FormatDirectorySuffix(GitMetadata? git)
    {
        if (git == null || !IsHexCommit(git.Commit))
        {
            return null;
        }
        var shortSha = git.Commit.Length > 7 ? git.Commit[..7].ToLowerInvariant() : git.Commit.ToLowerInvariant();
        return git.Dirty == true ? $"{shortSha}-dirty" : shortSha;
    }

    private static bool IsHexCommit(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 7 or > 40)
        {
            return false;
        }
        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }
        return true;
    }

    private static string? RunGit(params string[] args)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(2000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch
        {
            return null;
        }
    }
}
