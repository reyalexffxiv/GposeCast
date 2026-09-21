using System;
using System.Collections.Generic;
using System.Linq;

namespace GposeCast.Models;

/// <summary>
/// One cached folder in the pose-library navigation tree.
/// The node contains only in-memory catalog metadata; disk enumeration remains owned by <c>PoseCatalogService</c>.
/// </summary>
public sealed class PoseFolderNode
{
    private readonly List<PoseFolderNode> children = new();
    private readonly List<PoseEntry> directPoses = new();
    private readonly List<PoseEntry> descendantPoses = new();

    internal PoseFolderNode(string name, string relativePath)
    {
        Name = name;
        RelativePath = relativePath;
    }

    /// <summary>Folder name displayed in the navigation tree.</summary>
    public string Name { get; }

    /// <summary>Folder path relative to the configured pose-library root.</summary>
    public string RelativePath { get; }

    /// <summary>Cached child folders sorted by name.</summary>
    public IReadOnlyList<PoseFolderNode> Children => children;

    /// <summary>Pose files stored directly in this folder, sorted by relative path.</summary>
    public IReadOnlyList<PoseEntry> DirectPoses => directPoses;

    /// <summary>All poses in this folder and its descendants, sorted by relative path.</summary>
    public IReadOnlyList<PoseEntry> Poses => descendantPoses;

    /// <summary>Total number of poses below this node.</summary>
    public int TotalPoseCount => descendantPoses.Count;

    internal PoseFolderNode GetOrAddChild(string name, string relativePath)
    {
        var existing = children.FirstOrDefault(child =>
            string.Equals(child.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return existing;

        var created = new PoseFolderNode(name, relativePath);
        children.Add(created);
        return created;
    }

    internal void AddDirectPose(PoseEntry pose) => directPoses.Add(pose);

    internal void FinalizeIndex()
    {
        foreach (var child in children)
            child.FinalizeIndex();

        children.Sort((left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));

        directPoses.Sort((left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.RelativePath, right.RelativePath));

        descendantPoses.Clear();
        descendantPoses.AddRange(directPoses);
        foreach (var child in children)
            descendantPoses.AddRange(child.Poses);

        descendantPoses.Sort((left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.RelativePath, right.RelativePath));
    }
}
