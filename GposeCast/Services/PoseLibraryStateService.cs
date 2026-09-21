using System;
using System.Collections.Generic;
using System.Linq;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Owns persisted user-library state that is independent from filesystem discovery: favourites and successful-use history.
/// Stored paths are relative to the configured library root so moving an intact library does not invalidate the state.
/// </summary>
public sealed class PoseLibraryStateService
{
    private const int MaxRecentPoses = 30;

    private readonly Configuration configuration;
    private readonly PoseCatalogService catalog;

    public PoseLibraryStateService(Configuration configuration, PoseCatalogService catalog)
    {
        this.configuration = configuration;
        this.catalog = catalog;
        configuration.FavoritePosePaths ??= new List<string>();
        configuration.RecentPosePaths ??= new List<string>();
    }

    /// <summary>Whether this currently indexed pose is marked as a favourite.</summary>
    public bool IsFavourite(PoseEntry pose) =>
        configuration.FavoritePosePaths.Any(path =>
            string.Equals(path, pose.RelativePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Toggles one pose's favourite state and persists the change.</summary>
    public void ToggleFavourite(PoseEntry pose)
    {
        var index = configuration.FavoritePosePaths.FindIndex(path =>
            string.Equals(path, pose.RelativePath, StringComparison.OrdinalIgnoreCase));

        if (index >= 0)
            configuration.FavoritePosePaths.RemoveAt(index);
        else
            configuration.FavoritePosePaths.Add(pose.RelativePath);

        SaveSafely("favourite pose state");
    }


    /// <summary>Whether this pose is present in the persisted successful-Apply history.</summary>
    public bool IsRecent(PoseEntry pose) => configuration.RecentPosePaths.Any(path =>
        string.Equals(path, pose.RelativePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes one pose from Recently Used without touching the pose file itself.</summary>
    public void RemoveRecent(PoseEntry pose)
    {
        var removed = configuration.RecentPosePaths.RemoveAll(path =>
            string.Equals(path, pose.RelativePath, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
            SaveSafely("recent pose state");
    }

    /// <summary>Clears successful-use history without touching favourites, pose files, selection, or preview state.</summary>
    public void ClearRecent()
    {
        if (configuration.RecentPosePaths.Count == 0)
            return;

        configuration.RecentPosePaths.Clear();
        SaveSafely("recent pose state");
    }

    /// <summary>Moves persisted favourite/recent references after a pose file is renamed in place.</summary>
    public void ReplaceRelativePath(string oldRelativePath, string newRelativePath)
    {
        if (string.IsNullOrWhiteSpace(oldRelativePath) || string.IsNullOrWhiteSpace(newRelativePath))
            return;

        var changed = ReplacePath(configuration.FavoritePosePaths, oldRelativePath, newRelativePath);
        changed |= ReplacePath(configuration.RecentPosePaths, oldRelativePath, newRelativePath);
        if (changed)
            SaveSafely("renamed pose library state");
    }

    private static bool ReplacePath(List<string> paths, string oldRelativePath, string newRelativePath)
    {
        var changed = false;
        for (var index = 0; index < paths.Count; index++)
        {
            if (!string.Equals(paths[index], oldRelativePath, StringComparison.OrdinalIgnoreCase))
                continue;

            paths[index] = newRelativePath;
            changed = true;
        }

        if (!changed)
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        paths.RemoveAll(path => !seen.Add(path));
        return true;
    }

    /// <summary>Currently available favourite poses, sorted by pose name then relative path.</summary>
    public IReadOnlyList<PoseEntry> GetFavouritePoses() => configuration.FavoritePosePaths
        .Select(catalog.FindPoseByRelativePath)
        .Where(entry => entry is not null)
        .Cast<PoseEntry>()
        .OrderBy(entry => entry.FileName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Currently available recently applied poses, newest successful Apply first.</summary>
    public IReadOnlyList<PoseEntry> GetRecentPoses()
    {
        var result = new List<PoseEntry>();
        foreach (var relativePath in configuration.RecentPosePaths)
        {
            var pose = catalog.FindPoseByRelativePath(relativePath);
            if (pose is not null)
                result.Add(pose);
        }

        return result;
    }

    /// <summary>
    /// Records a pose only after the world-actor Apply operation succeeds. Browsing/previewing never affects recents.
    /// </summary>
    public void RecordSuccessfulApply(string fullPath)
    {
        var pose = catalog.FindPoseByFullPath(fullPath);
        if (pose is null)
            return;

        configuration.RecentPosePaths.RemoveAll(path =>
            string.Equals(path, pose.RelativePath, StringComparison.OrdinalIgnoreCase));
        configuration.RecentPosePaths.Insert(0, pose.RelativePath);

        if (configuration.RecentPosePaths.Count > MaxRecentPoses)
            configuration.RecentPosePaths.RemoveRange(
                MaxRecentPoses,
                configuration.RecentPosePaths.Count - MaxRecentPoses);

        SaveSafely("recent pose state");
    }

    private void SaveSafely(string description)
    {
        try
        {
            configuration.Save();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Gpose Cast: could not save {description}.");
        }
    }
}
