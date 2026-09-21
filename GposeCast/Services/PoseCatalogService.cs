using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Maintains the cached standard-.pose library index used by the Pose Browser.
/// Disk enumeration happens only when the folder changes or the user explicitly refreshes.
/// </summary>
public sealed class PoseCatalogService
{
    private readonly Configuration configuration;
    private readonly List<PoseEntry> poses = new();
    private readonly Dictionary<string, PoseEntry> poseByFullPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PoseEntry> poseByRelativePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PoseFolderNode> folderByRelativePath = new(StringComparer.OrdinalIgnoreCase);
    private PoseFolderNode rootNode = new(string.Empty, string.Empty);

    public PoseCatalogService(Configuration configuration)
    {
        this.configuration = configuration;
        Refresh();
    }

    /// <summary>Configured root folder for pose files.</summary>
    public string RootFolder => configuration.PoseLibraryPath ?? string.Empty;

    /// <summary>Cached pose entries sorted by relative path.</summary>
    public IReadOnlyList<PoseEntry> Poses => poses;

    /// <summary>Cached filesystem navigation tree. The synthetic root itself is not shown in the UI.</summary>
    public PoseFolderNode RootNode => rootNode;

    /// <summary>Last catalog status or validation error.</summary>
    public string StatusMessage { get; private set; } = "Choose a pose folder.";

    /// <summary>Whether the last catalog operation failed.</summary>
    public bool StatusIsError { get; private set; }

    /// <summary>Updates the persisted pose root and refreshes the complete in-memory index.</summary>
    public bool SetRootFolder(string path)
    {
        var normalized = path?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || !Directory.Exists(normalized))
        {
            StatusIsError = true;
            StatusMessage = "The selected pose folder does not exist.";
            return false;
        }

        try
        {
            normalized = Path.GetFullPath(normalized);
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = $"Could not use that pose folder: {ex.Message}";
            return false;
        }

        configuration.PoseLibraryPath = normalized;
        configuration.Save();
        Refresh();
        return !StatusIsError;
    }

    /// <summary>Returns an indexed pose by absolute path, or null when it is outside/not present in the current library.</summary>
    public PoseEntry? FindPoseByFullPath(string fullPath) =>
        string.IsNullOrWhiteSpace(fullPath) ? null : poseByFullPath.GetValueOrDefault(fullPath);

    /// <summary>Returns an indexed pose by path relative to the current library root.</summary>
    public PoseEntry? FindPoseByRelativePath(string relativePath) =>
        string.IsNullOrWhiteSpace(relativePath) ? null : poseByRelativePath.GetValueOrDefault(relativePath);

    /// <summary>Returns an indexed folder by its path relative to the current library root.</summary>
    public PoseFolderNode? FindFolder(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return rootNode;

        return folderByRelativePath.GetValueOrDefault(relativePath);
    }

    /// <summary>
    /// Renames one indexed .pose file in place. Files never leave their current folder; the catalog is rebuilt on success.
    /// </summary>
    public bool TryRenamePose(PoseEntry pose, string requestedName, out PoseEntry? renamedPose)
    {
        renamedPose = null;
        StatusIsError = false;

        var indexedPose = FindPoseByFullPath(pose.FullPath);
        if (indexedPose is null)
        {
            StatusIsError = true;
            StatusMessage = "That pose is no longer present in the current library.";
            return false;
        }

        var newName = requestedName?.Trim() ?? string.Empty;
        if (newName.EndsWith(".pose", StringComparison.OrdinalIgnoreCase))
            newName = newName[..^5].TrimEnd();

        if (newName.Length == 0)
        {
            StatusIsError = true;
            StatusMessage = "Pose name cannot be empty.";
            return false;
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            newName.Contains(Path.DirectorySeparatorChar) ||
            newName.Contains(Path.AltDirectorySeparatorChar))
        {
            StatusIsError = true;
            StatusMessage = "Pose name contains characters that are not valid in a file name.";
            return false;
        }

        var directory = Path.GetDirectoryName(indexedPose.FullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            StatusIsError = true;
            StatusMessage = "Could not resolve the pose folder.";
            return false;
        }

        var newFullPath = Path.Combine(directory, newName + ".pose");
        if (string.Equals(newFullPath, indexedPose.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            renamedPose = indexedPose;
            return true;
        }

        if (File.Exists(newFullPath))
        {
            StatusIsError = true;
            StatusMessage = $"A pose named '{newName}' already exists in this folder.";
            return false;
        }

        try
        {
            File.Move(indexedPose.FullPath, newFullPath);
            var newRelativePath = Path.GetRelativePath(RootFolder, newFullPath);
            Refresh();
            renamedPose = FindPoseByRelativePath(newRelativePath);
            if (renamedPose is null)
            {
                StatusIsError = true;
                StatusMessage = "The pose was renamed, but the refreshed library could not index it.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = $"Could not rename the pose: {ex.Message}";
            Plugin.Log.Warning(ex, $"Gpose Cast: failed to rename pose '{indexedPose.FullPath}'.");
            return false;
        }
    }

    /// <summary>Re-enumerates standard .pose files and rebuilds the cached folder tree/lookups.</summary>
    public void Refresh()
    {
        poses.Clear();
        poseByFullPath.Clear();
        poseByRelativePath.Clear();
        folderByRelativePath.Clear();
        rootNode = new PoseFolderNode(string.Empty, string.Empty);
        folderByRelativePath[string.Empty] = rootNode;
        StatusIsError = false;

        if (string.IsNullOrWhiteSpace(RootFolder))
        {
            StatusMessage = "Choose a pose folder.";
            return;
        }

        if (!Directory.Exists(RootFolder))
        {
            StatusIsError = true;
            StatusMessage = "The configured pose folder no longer exists.";
            return;
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive,
                ReturnSpecialDirectories = false,
            };

            poses.AddRange(Directory
                .EnumerateFiles(RootFolder, "*.pose", options)
                .Select(path => new PoseEntry(path, Path.GetRelativePath(RootFolder, path)))
                .OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase));

            foreach (var pose in poses)
            {
                poseByFullPath[pose.FullPath] = pose;
                poseByRelativePath[pose.RelativePath] = pose;
                AddPoseToFolderTree(pose);
            }

            rootNode.FinalizeIndex();

            StatusMessage = poses.Count == 1
                ? "1 pose found."
                : $"{poses.Count} poses found.";
        }
        catch (Exception ex)
        {
            poses.Clear();
            poseByFullPath.Clear();
            poseByRelativePath.Clear();
            folderByRelativePath.Clear();
            rootNode = new PoseFolderNode(string.Empty, string.Empty);
            folderByRelativePath[string.Empty] = rootNode;
            StatusIsError = true;
            StatusMessage = $"Could not scan the pose folder: {ex.Message}";
            Plugin.Log.Warning(ex, $"Gpose Cast: failed to scan pose library '{RootFolder}'.");
        }
    }

    private void AddPoseToFolderTree(PoseEntry pose)
    {
        var directory = Path.GetDirectoryName(pose.RelativePath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            rootNode.AddDirectPose(pose);
            return;
        }

        var current = rootNode;
        var currentRelativePath = string.Empty;
        foreach (var segment in directory.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentRelativePath = currentRelativePath.Length == 0
                ? segment
                : Path.Combine(currentRelativePath, segment);

            current = current.GetOrAddChild(segment, currentRelativePath);
            folderByRelativePath[currentRelativePath] = current;
        }

        current.AddDirectPose(pose);
    }
}
