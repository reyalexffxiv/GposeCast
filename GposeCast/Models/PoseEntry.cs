using System;
using System.IO;

namespace GposeCast.Models;

/// <summary>
/// One pose file discovered in the user's configured pose library.
/// This model intentionally represents only library metadata; applying a pose is owned by a pose provider.
/// </summary>
public sealed record PoseEntry(string FullPath, string RelativePath)
{
    /// <summary>File name shown in the compact pose list.</summary>
    public string FileName => Path.GetFileNameWithoutExtension(FullPath);

    /// <summary>Relative folder shown beside the pose name.</summary>
    public string Folder
    {
        get
        {
            var directory = Path.GetDirectoryName(RelativePath);
            return string.IsNullOrWhiteSpace(directory) ? "." : directory;
        }
    }

    /// <summary>Checks the file name, folder, and relative path for a case-insensitive search term.</summary>
    public bool MatchesSearch(string searchText)
    {
        var query = searchText.Trim();
        if (query.Length == 0)
            return true;

        return FileName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || Folder.Contains(query, StringComparison.OrdinalIgnoreCase)
            || RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}
